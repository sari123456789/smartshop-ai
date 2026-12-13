"""Service authentication tests. Token verification uses a test double that emulates Google's audience
check; real Google-issued tokens are only verified on Cloud Run (Phase 7B)."""

from __future__ import annotations

import uuid
from typing import Any

import pytest
from fastapi.testclient import TestClient

from app.agent_service import AgentService
from app.config import ConfigurationError, load_settings, validate_production
from app.main import CloudLoggingFormatter, create_app
from app.schemas import ChatResponse
from tests.conftest import make_request, make_settings

AUDIENCE = "https://smartshop-ai.example.test"
CALLER = "smartshop-api@test-project.iam.gserviceaccount.com"
VALID = f"google|{CALLER}|{AUDIENCE}"


class FakeVerifier:
    """Accepts "google|email|audience[|unverified]" only for the expected audience."""

    def verify(self, token: str, audience: str) -> dict[str, Any] | None:
        parts = token.split("|")
        if len(parts) not in (3, 4) or parts[0] != "google" or parts[2] != audience:
            return None
        return {"email": parts[1], "email_verified": len(parts) == 3, "iss": "https://accounts.google.com", "aud": parts[2]}


class StubAgent:
    model_name = "stub"
    calls = 0

    async def chat(self, request):
        StubAgent.calls += 1
        return 200, ChatResponse(request_id="r", ai_mode="mock", response_type="clarification", message="?")


def production_settings(**overrides: Any):
    values: dict[str, Any] = dict(
        app_env="production", service_auth_enabled=True, service_auth_audience=AUDIENCE,
        service_auth_allowed_callers=(CALLER,), mcp_url="https://smartshop-api.example.test/mcp",
        mcp_auth_audience="https://smartshop-api.example.test",
    )
    values.update(overrides)
    return make_settings(**values)


@pytest.fixture
def client() -> TestClient:
    StubAgent.calls = 0
    with TestClient(create_app(production_settings(), StubAgent(), FakeVerifier())) as test_client:
        yield test_client


def chat_body() -> dict:
    return {"runId": str(uuid.uuid4()), "message": "נעליים"}


@pytest.mark.parametrize("authorization, status", [
    (None, 401),
    ("Basic abc", 401),
    ("Bearer not-a-google-token", 401),
    (f"Bearer google|{CALLER}|https://other-service.example.test", 401),
    (f"Bearer google|attacker@evil.iam.gserviceaccount.com|{AUDIENCE}", 403),
    (f"Bearer google|{CALLER}|{AUDIENCE}|unverified", 403),
])
def test_production_rejects_missing_invalid_and_unauthorized_callers(client: TestClient, authorization, status) -> None:
    headers = {"Authorization": authorization} if authorization else {}
    response = client.post("/agent/chat", json=chat_body(), headers=headers)
    assert response.status_code == status
    assert StubAgent.calls == 0


def test_authentication_runs_before_body_validation(client: TestClient) -> None:
    assert client.post("/agent/chat", json={"bad": "body"}).status_code == 401


def test_client_supplied_identity_headers_are_ignored(client: TestClient) -> None:
    response = client.post("/agent/chat", json=chat_body(), headers={
        "X-Serverless-Authorization": f"Bearer {VALID}",
        "X-Goog-Authenticated-User-Email": f"accounts.google.com:{CALLER}",
    })
    assert response.status_code == 401


def test_authorized_service_identity_reaches_the_agent(client: TestClient) -> None:
    response = client.post("/agent/chat", json=chat_body(), headers={"Authorization": f"Bearer {VALID}"})
    assert response.status_code == 200
    assert StubAgent.calls == 1


def test_health_stays_public_for_platform_probes(client: TestClient) -> None:
    assert client.get("/health").status_code == 200


def test_development_keeps_the_local_workflow_without_tokens() -> None:
    with TestClient(create_app(make_settings(), StubAgent(), FakeVerifier())) as local:
        assert local.post("/agent/chat", json=chat_body()).status_code == 200


@pytest.mark.parametrize("override, expected", [
    ({"service_auth_enabled": False}, "SERVICE_AUTH_ENABLED"),
    ({"service_auth_audience": None}, "SERVICE_AUTH_AUDIENCE"),
    ({"service_auth_allowed_callers": ()}, "SERVICE_AUTH_ALLOWED_CALLERS"),
    ({"mcp_url": "http://smartshop-api/mcp"}, "MCP_URL"),
    ({"mcp_auth_audience": None}, "MCP_AUTH_AUDIENCE"),
])
def test_production_configuration_is_validated(override, expected) -> None:
    assert validate_production(production_settings()) == []
    assert any(expected in error for error in validate_production(production_settings(**override)))
    assert validate_production(make_settings(**override)) == []


def test_load_settings_fails_fast_in_production(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr("app.config.load_dotenv", lambda: None)
    for name in ("SERVICE_AUTH_ENABLED", "SERVICE_AUTH_AUDIENCE", "SERVICE_AUTH_ALLOWED_CALLERS", "MCP_AUTH_AUDIENCE"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("AI_MODE", "mock")
    monkeypatch.setenv("APP_ENV", "production")
    with pytest.raises(ConfigurationError, match="SERVICE_AUTH_AUDIENCE"):
        load_settings()

    monkeypatch.setenv("SERVICE_AUTH_AUDIENCE", AUDIENCE)
    monkeypatch.setenv("SERVICE_AUTH_ALLOWED_CALLERS", f" {CALLER.upper()} ")
    monkeypatch.setenv("MCP_URL", "https://smartshop-api.example.test/mcp")
    monkeypatch.setenv("MCP_AUTH_AUDIENCE", "https://smartshop-api.example.test")
    settings = load_settings()
    assert settings.service_auth_enabled and settings.service_auth_allowed_callers == (CALLER,)


class FakeTokens:
    def __init__(self, fail: bool = False) -> None:
        self.fail = fail
        self.audiences: list[str] = []

    def get(self, audience: str) -> str:
        self.audiences.append(audience)
        if self.fail:
            raise RuntimeError("metadata server unavailable")
        return f"id-token-for-{audience}"


async def test_mcp_calls_carry_an_id_token_for_the_csharp_audience() -> None:
    tokens = FakeTokens()
    service = AgentService(production_settings(), identity_tokens=tokens)
    headers = await service.mcp_headers("run-1")
    assert headers == {"X-SmartShop-Run-Id": "run-1", "Authorization": "Bearer id-token-for-https://smartshop-api.example.test"}
    assert await AgentService(make_settings(), identity_tokens=tokens).mcp_headers("run-2") == {"X-SmartShop-Run-Id": "run-2"}


async def test_mcp_is_not_called_without_an_identity_token() -> None:
    service = AgentService(production_settings(), identity_tokens=FakeTokens(fail=True))
    status, response = await service.chat(make_request("נעליים"))
    assert status == 503 and response.error_code == "mcp_unavailable"
    assert response.tool_executions == []


def test_cloud_logs_are_json_with_severity() -> None:
    import json
    import logging

    record = logging.LogRecord("smartshop", logging.WARNING, __file__, 1, "Request rejected: %s", ("missing_token",), None)
    entry = json.loads(CloudLoggingFormatter().format(record))
    assert entry == {"severity": "WARNING", "message": "Request rejected: missing_token", "logger": "smartshop"}


def test_real_google_verifier_fails_closed_on_malformed_tokens() -> None:
    # Production verifier, no test double: malformed tokens are rejected (401 path), never raise.
    from app.security import GoogleTokenVerifier

    for token in ("abc.def.ghi", "not-a-jwt", ""):
        assert GoogleTokenVerifier().verify(token, AUDIENCE) is None
