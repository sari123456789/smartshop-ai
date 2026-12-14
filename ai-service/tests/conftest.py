from __future__ import annotations

import asyncio
import uuid
from collections.abc import Callable
from typing import Any, AsyncGenerator

import httpx
import pytest
from google.adk.models import BaseLlm, LlmCapabilities, LlmRequest, LlmResponse
from google.genai import types

from app.config import Settings
from app.schemas import ChatRequest
from app.trust import FINAL_ANSWER_TOOL

BACKEND_URL = "http://127.0.0.1:5187"
MCP_URL = f"{BACKEND_URL}/mcp"
AI_SERVICE_URL = "http://127.0.0.1:8081"


def make_settings(**overrides: Any) -> Settings:
    values: dict[str, Any] = dict(
        ai_mode="mock",
        mcp_url=MCP_URL,
        vertex_model="gemini-2.5-flash",
        google_cloud_project=None,
        google_cloud_location="us-central1",
        request_timeout_seconds=30.0,
    )
    values.update(overrides)
    return Settings(**values)


def _reachable(url: str, ok: tuple[int, ...]) -> bool:
    try:
        return httpx.get(url, timeout=2.0).status_code in ok
    except httpx.HTTPError:
        return False


# GET on the stateless MCP endpoint returns 405 when the server is up.
requires_backend = pytest.mark.skipif(not _reachable(MCP_URL, (200, 400, 405, 406)), reason="C# backend / MCP is not running")
requires_full_stack = pytest.mark.skipif(
    not (_reachable(MCP_URL, (200, 400, 405, 406)) and _reachable(f"{AI_SERVICE_URL}/health", (200,))),
    reason="C# backend and AI service (AI_MODE=mock on 8081) must both be running",
)


def create_run(message: str, filters: dict | None = None, previous_results: list[dict] | None = None) -> uuid.UUID:
    """Obtains an authorized AgentRun from the Development-only helper endpoint."""
    response = httpx.post(f"{BACKEND_URL}/internal/dev/agent-runs", timeout=10.0, json={
        "message": message, "filters": filters, "previousResults": previous_results or [],
    })
    response.raise_for_status()
    return uuid.UUID(response.json()["runId"])


def make_request(message: str, run_id: uuid.UUID | None = None, **context: Any) -> ChatRequest:
    return ChatRequest.model_validate({"runId": str(run_id or uuid.uuid4()), "message": message, "context": context})


def call(name: str, args: dict[str, Any]) -> types.Part:
    return types.Part(function_call=types.FunctionCall(id=f"t-{uuid.uuid4().hex[:8]}", name=name, args=args))


def final(response_type: str, exact: list[int] | None = None, alternative: list[int] | None = None,
          referenced: list[int] | None = None, evidence: list[str] | None = None,
          evidence_variant_ids: list[int] | None = None, evidence_preferences: list[str] | None = None) -> types.Part:
    return call(FINAL_ANSWER_TOOL, {
        "response_type": response_type,
        "message": "תשובת בדיקה",
        "exact_variant_ids": exact or [],
        "alternative_variant_ids": alternative or [],
        "referenced_variant_ids": referenced or [],
        "evidence_quotes": evidence or [],
        "evidence_variant_ids": evidence_variant_ids or [],
        "evidence_preferences": evidence_preferences or [],
    })


def function_responses(request: LlmRequest) -> list[tuple[str, dict[str, Any]]]:
    return [
        (part.function_response.name, part.function_response.response)
        for content in request.contents
        for part in content.parts or []
        if part.function_response
    ]


def structured(response: dict[str, Any]) -> dict[str, Any]:
    return response.get("structuredContent") or {}


class ScriptedLlm(BaseLlm):
    """Test model whose next step is decided by a plain Python function."""

    model: str = "scripted-test-model"
    planner: Callable[[LlmRequest], types.Part]
    delay_seconds: float = 0.0

    @property
    def capabilities(self) -> LlmCapabilities:
        return LlmCapabilities(output_schema_and_tools=False)

    async def generate_content_async(
        self, llm_request: LlmRequest, stream: bool = False
    ) -> AsyncGenerator[LlmResponse, None]:
        if self.delay_seconds:
            await asyncio.sleep(self.delay_seconds)
        yield LlmResponse(content=types.Content(role="model", parts=[self.planner(llm_request)]))
