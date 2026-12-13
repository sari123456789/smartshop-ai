"""FastAPI entry point: uvicorn app.main:app --port 8081"""

from __future__ import annotations

import json
import logging
import os
from contextlib import asynccontextmanager

from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse

from .agent_service import AgentService
from .config import Settings, load_settings
from .schemas import ChatRequest, ChatResponse, HealthResponse
from .security import GoogleTokenVerifier, TokenVerifier, require_service_identity


class CloudLoggingFormatter(logging.Formatter):
    """One JSON object per line with "severity" and "message", as parsed by Cloud Logging."""

    def format(self, record: logging.LogRecord) -> str:
        entry = {"severity": record.levelname, "message": record.getMessage(), "logger": record.name}
        if record.exc_info:
            entry["exception"] = record.exc_info[0].__name__ if record.exc_info[0] else "Exception"
        if isinstance(fields := getattr(record, "model_error", None), dict):
            entry["modelError"] = fields
        return json.dumps(entry, ensure_ascii=False)


def configure_logging() -> None:
    handler = logging.StreamHandler()
    if os.getenv("APP_ENV", "").strip().lower() == "production":
        handler.setFormatter(CloudLoggingFormatter())
    else:
        handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(name)s %(message)s"))
    logging.basicConfig(level=logging.INFO, handlers=[handler], force=True)


configure_logging()


def create_app(
    settings: Settings | None = None,
    agent_service: AgentService | None = None,
    token_verifier: TokenVerifier | None = None,
) -> FastAPI:
    @asynccontextmanager
    async def lifespan(app: FastAPI):
        resolved = settings or load_settings()
        app.state.settings = resolved
        app.state.agent = agent_service or AgentService(resolved)
        app.state.token_verifier = token_verifier or GoogleTokenVerifier()
        logging.getLogger("smartshop").info(
            "AI service started: env=%s ai_mode=%s service_auth=%s", resolved.app_env, resolved.ai_mode, resolved.service_auth_enabled
        )
        yield

    app = FastAPI(title="SmartShop AI Service", version="0.7.0", lifespan=lifespan)

    @app.get("/health", response_model=HealthResponse, response_model_by_alias=True)
    async def health(request: Request) -> HealthResponse:
        # Liveness only: depending on MCP here would let a C# outage restart this service too.
        return HealthResponse(
            status="ok",
            ai_mode=request.app.state.settings.ai_mode,
            model=request.app.state.agent.model_name,
        )

    @app.post(
        "/agent/chat",
        response_model=ChatResponse,
        response_model_by_alias=True,
        dependencies=[Depends(require_service_identity)],
    )
    async def chat(body: ChatRequest, request: Request) -> JSONResponse:
        max_chars = request.app.state.settings.max_input_chars
        if len(body.message) > max_chars:
            raise HTTPException(status_code=422, detail=f"message must be at most {max_chars} characters")
        status, response = await request.app.state.agent.chat(body)
        return JSONResponse(status_code=status, content=response.model_dump(mode="json", by_alias=True))

    return app


app = create_app()
