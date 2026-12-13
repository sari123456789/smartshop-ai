"""Service-to-service authentication with Google-issued OIDC ID tokens."""

from __future__ import annotations

import logging
import threading
import time
from typing import Any, Protocol

from fastapi import HTTPException, Request
from google.auth.transport.requests import Request as GoogleAuthRequest
from google.oauth2 import id_token
from starlette.concurrency import run_in_threadpool

logger = logging.getLogger("smartshop.security")

# Refresh well before the one-hour lifetime of Google ID tokens.
TOKEN_CACHE_SECONDS = 45 * 60


class TokenVerifier(Protocol):
    def verify(self, token: str, audience: str) -> dict[str, Any] | None:
        """Returns verified claims, or None for any invalid token."""


class GoogleTokenVerifier:
    """Official google-auth verification: signature against Google's keys, issuer
    (accounts.google.com), audience and expiry."""

    def __init__(self) -> None:
        self._request = GoogleAuthRequest()

    def verify(self, token: str, audience: str) -> dict[str, Any] | None:
        try:
            return id_token.verify_oauth2_token(token, self._request, audience=audience, clock_skew_in_seconds=30)
        except Exception as error:  # noqa: BLE001 - fail closed on any verification or key-fetch failure
            logger.warning("Rejected service token: %s", type(error).__name__)
            return None


class IdentityTokenProvider(Protocol):
    def get(self, audience: str) -> str: ...


class GoogleIdentityTokenProvider:
    """Mints ID tokens for the attached service account (Cloud Run metadata server) and caches them."""

    def __init__(self) -> None:
        self._request = GoogleAuthRequest()
        self._cache: dict[str, tuple[str, float]] = {}
        self._lock = threading.Lock()

    def get(self, audience: str) -> str:
        with self._lock:
            cached = self._cache.get(audience)
            if cached and cached[1] > time.monotonic():
                return cached[0]
        token = id_token.fetch_id_token(self._request, audience)
        with self._lock:
            self._cache[audience] = (token, time.monotonic() + TOKEN_CACHE_SECONDS)
        return token


async def require_service_identity(request: Request) -> None:
    """FastAPI dependency. Reads only the standard Authorization header; other identity headers are ignored."""
    settings = request.app.state.settings
    if not settings.service_auth_enabled:
        return

    header = request.headers.get("authorization", "")
    if not header.startswith("Bearer ") or len(header) <= len("Bearer "):
        _reject(401, "missing_token")
    verifier: TokenVerifier = request.app.state.token_verifier
    claims = await run_in_threadpool(verifier.verify, header[len("Bearer "):].strip(), settings.service_auth_audience)
    if claims is None:
        _reject(401, "invalid_token")

    email = str(claims.get("email", "")).lower()
    if claims.get("email_verified") is not True or email not in settings.service_auth_allowed_callers:
        logger.warning("Caller not allowed: %s", email or "<no email>")
        _reject(403, "caller_not_allowed")


def _reject(status: int, reason: str) -> None:
    logger.warning("Request rejected: %s", reason)
    headers = {"WWW-Authenticate": "Bearer"} if status == 401 else None
    raise HTTPException(status_code=status, detail=reason, headers=headers)
