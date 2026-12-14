"""Tests that do not need the C# backend: HTTP contract, config, trust ledger, failures."""

from __future__ import annotations

import uuid

import pytest
from fastapi.testclient import TestClient
from google.adk.models.google_llm import Gemini

from app.agent_service import AgentService
from app.config import ConfigurationError, load_settings
from app.main import create_app
from app.mock_model import DeterministicShoppingLlm, propose_changes
from app.trust import FinalAnswer, RunLedger
from tests.conftest import make_request, make_settings

RUN_ID = str(uuid.uuid4())


@pytest.fixture
def client() -> TestClient:
    settings = make_settings(max_input_chars=50)
    with TestClient(create_app(settings, AgentService(settings))) as test_client:
        yield test_client


def test_health_reports_explicit_mock_mode(client: TestClient) -> None:
    response = client.get("/health")
    assert response.status_code == 200
    assert response.json() == {"status": "ok", "aiMode": "mock", "model": "smartshop-deterministic-mock"}


@pytest.mark.parametrize("body", [
    {},
    {"runId": RUN_ID},
    {"runId": RUN_ID, "message": "   "},
    {"runId": "not-a-uuid", "message": "נעליים"},
    {"message": "נעליים"},
    {"runId": RUN_ID, "message": "נעליים", "extra": 1},
    {"runId": RUN_ID, "message": "א" * 51},
    {"runId": RUN_ID, "message": "נעליים", "context": {"history": [{"role": "user", "content": "x"}] * 11}},
    {"runId": RUN_ID, "message": "נעליים", "context": {"approvedFilters": {"brand": "x"}}},
])
def test_invalid_chat_requests_are_rejected(client: TestClient, body: dict) -> None:
    assert client.post("/agent/chat", json=body).status_code == 422


def test_ai_mode_must_be_explicit(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr("app.config.load_dotenv", lambda: None)
    monkeypatch.delenv("AI_MODE", raising=False)
    with pytest.raises(ConfigurationError):
        load_settings()
    monkeypatch.setenv("AI_MODE", "vertex")
    monkeypatch.delenv("GOOGLE_CLOUD_PROJECT", raising=False)
    with pytest.raises(ConfigurationError):
        load_settings()


def test_mock_proposes_changes_with_verbatim_evidence() -> None:
    message = "אני מחפשת נעליים בצבע לבן במידה 38 עד 300 שקל"
    changes = {change["field"]: change for change in propose_changes(message)}
    assert {field: change["value"] for field, change in changes.items()} == {
        "category": "shoes", "color": "white", "size": "38", "maxPrice": "300",
    }
    assert all(change["evidence"] in message for change in changes.values())


def test_mock_proposes_clear_and_reset() -> None:
    assert propose_changes("לא משנה הצבע") == [{"field": "color", "op": "clear", "evidence": "לא משנה הצבע"}]
    reset = propose_changes("חיפוש חדש: חולצות")
    assert reset[0] == {"field": "all", "op": "reset", "evidence": "חיפוש חדש"}
    assert reset[1]["value"] == "shirts"
    assert propose_changes("ובשחור?")[0]["value"] == "black"


def _search(version: int, ids: list[int], status: str = "ok") -> dict:
    return {"structuredContent": {"status": status, "filterVersion": version, "results": [{"productId": i, "variants": [{"variantId": i}]} for i in ids]}}


def test_ledger_rejects_invented_and_misclassified_ids() -> None:
    ledger = RunLedger(max_tool_calls=10)
    ledger.record_tool("1", "search_products", {}, _search(1, [1, 2]))
    ledger.record_tool("2", "find_alternatives", {}, {"structuredContent": {"alternatives": [{"variant": {"variantId": 7}}]}})
    assert ledger.validate(FinalAnswer("recommendations", "m", [1, 2], [])).accepted
    assert ledger.validate(FinalAnswer("recommendations", "m", [999], [])).rejected_ids == [999]
    assert not ledger.validate(FinalAnswer("recommendations", "m", [7], [])).accepted
    assert not ledger.validate(FinalAnswer("alternatives", "m", [], [1])).accepted
    assert ledger.validate(FinalAnswer("alternatives", "m", [], [7])).accepted


def test_ledger_rejects_results_made_stale_by_a_filter_change() -> None:
    ledger = RunLedger(max_tool_calls=10)
    ledger.record_tool("1", "search_products", {}, _search(1, [1, 2]))
    ledger.record_tool("2", "search_products", {}, _search(2, [3]))
    assert not ledger.validate(FinalAnswer("recommendations", "m", [1], [])).accepted
    assert ledger.validate(FinalAnswer("recommendations", "m", [3], [])).accepted
    # A rejected change keeps the version, so the last valid results stay valid.
    ledger.record_tool("3", "search_products", {}, _search(2, [], status="rejected"))
    assert ledger.validate(FinalAnswer("recommendations", "m", [3], [])).accepted


def test_ledger_details_authorize_only_references() -> None:
    ledger = RunLedger(max_tool_calls=10)
    ledger.record_tool("1", "get_product_details", {}, {"structuredContent": {"status": "found", "variant": {"id": 5}}})
    assert not ledger.validate(FinalAnswer("recommendations", "m", [5], [])).accepted
    assert ledger.validate(FinalAnswer("product_details", "m", [], [], [5])).accepted


def test_ledger_ignores_tool_errors() -> None:
    ledger = RunLedger(max_tool_calls=10)
    ledger.record_tool("1", "search_products", {}, {"error": "MCP tool execution failed"})
    assert ledger.executions[0].status == "error"
    assert ledger.latest_search is None


async def test_mcp_unavailable_is_reported() -> None:
    settings = make_settings(mcp_url="http://127.0.0.1:1/mcp", mcp_timeout_seconds=3.0)
    status, response = await AgentService(settings).chat(make_request("נעליים בצבע לבן"))
    assert status == 503
    assert response.response_type == "error" and response.error_code == "mcp_unavailable"
    assert response.recommended_variant_ids == []


def test_vertex_mode_builds_gemini_not_mock() -> None:
    service = AgentService(make_settings(ai_mode="vertex", google_cloud_project="p"))
    model = service._default_model_factory()
    assert isinstance(model, Gemini) and not isinstance(model, DeterministicShoppingLlm)


def test_mock_proposes_soft_preferences_in_the_users_words() -> None:
    message = "אני מחפשת נעליים נוחות להליכה במידה 38"
    preference = next(change for change in propose_changes(message) if change["field"].startswith("preference."))
    assert preference == {"field": "preference.feature", "op": "set", "value": "נוחות להליכה", "evidence": "נוחות להליכה"}


def test_mock_clears_only_existing_preferences() -> None:
    assert propose_changes("בלי העדפות", {"feature": "נוח", "style": "אלגנטי"}) == [
        {"field": "preference.feature", "op": "clear", "evidence": "בלי העדפות"},
        {"field": "preference.style", "op": "clear", "evidence": "בלי העדפות"},
    ]
    assert propose_changes("בלי העדפות", {}) == []


def test_mock_asks_about_ambiguous_word_unless_context_decides():
    from app.mock_model import _AMBIGUOUS_WORDS, _ambiguity_question
    question = _AMBIGUOUS_WORDS["לבנות"][1]
    assert _ambiguity_question("מעילים לבנות", None) == question
    assert _ambiguity_question("מעילים בצבע לבן", None) is None
    assert _ambiguity_question("מעילים לבנות", question) is None
