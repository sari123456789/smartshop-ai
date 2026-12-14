"""ADK Runner -> MCP (Streamable HTTP, run header) -> C# backend -> PostgreSQL, called in-process."""

from __future__ import annotations

import logging
import uuid

import pytest
from google.adk.models.google_llm import Gemini
from google.genai import errors as genai_errors

from app.agent_service import AgentService
from app.mock_model import MOCK_LABEL
from tests.conftest import (ScriptedLlm, call, create_run, final, function_responses, make_request, make_settings,
                            requires_backend, structured)

pytestmark = [pytest.mark.integration, requires_backend]

SEARCH = "אני מחפשת נעליים בצבע לבן במידה 38 עד 300 שקל"


async def test_mock_agent_searches_real_catalog_through_authorized_run() -> None:
    status, response = await AgentService(make_settings()).chat(make_request(SEARCH, create_run(SEARCH)))
    assert status == 200
    # המצב מסומן ב-ai_mode; התווית הגלויה למשתמשת מתווספת ב-C#, לא בטקסט של המודל.
    assert response.ai_mode == "mock" and response.message and MOCK_LABEL not in response.message
    assert response.response_type == "recommendations" and response.recommended_variant_ids
    search = response.tool_executions[0]
    assert search.name == "search_products" and search.status == "ok"
    assert {change["field"] for change in search.arguments["changes"]} == {"category", "color", "size", "maxPrice"}


async def test_run_id_is_transport_metadata_not_a_model_argument() -> None:
    seen: list[str] = []

    def planner(request):
        seen.extend(str(content.parts) for content in request.contents)
        return final("clarification")

    run_id = create_run("שלום")
    await AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner)).chat(make_request("שלום", run_id))
    assert seen and all(str(run_id) not in text for text in seen)


async def test_unknown_run_id_is_rejected_by_the_backend() -> None:
    def planner(request):
        responses = function_responses(request)
        if not responses:
            return call("search_products", {"changes": []})
        assert "error" in responses[-1][1]
        return final("clarification")

    service = AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner))
    status, response = await service.chat(make_request("נעליים", uuid.uuid4()))
    assert response.tool_executions[0].status == "error"
    assert response.recommended_variant_ids == []


async def test_invented_variant_id_is_never_shown() -> None:
    # מזהה מומצא לא מוצג לעולם. כשיש אסמכתת חיפוש תקפה בתור, התשובה מתאוששת למוצרים מתוכה בלבד
    # (C# מאמת אותם מחדש ומציג Fallback במקום טקסט המודל); בלי אסמכתה - הדחייה נשארת (ראו test_evidence).
    def planner(request):
        if not function_responses(request):
            return call("search_products", {"changes": [{"field": "category", "op": "set", "value": "shoes", "evidence": "נעליים"}]})
        return final("recommendations", exact=[999_999])

    service = AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner))
    status, response = await service.chat(make_request("נעליים", create_run("נעליים")))
    assert status == 200 and response.ids_recovered == "substituted"
    assert 999_999 not in response.recommended_variant_ids and response.recommended_variant_ids


async def test_id_from_details_tool_is_not_a_recommendation() -> None:
    run_id = create_run("פרטים על מוצר 1", previous_results=[{"position": 1, "variantId": 1, "productId": 1, "kind": "exact"}])

    def planner(request):
        if not function_responses(request):
            return call("get_product_details", {"position": 1})
        return final("recommendations", exact=[1])

    service = AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner))
    status, response = await service.chat(make_request("פרטים על מוצר 1", run_id))
    assert status == 502 and response.error_code == "validation_failed"


async def test_tool_call_limit_stops_loop() -> None:
    looping = ScriptedLlm(planner=lambda r: call("search_products", {"changes": []}))
    service = AgentService(make_settings(max_tool_calls=2, max_model_calls=10), model_factory=lambda: looping)
    status, response = await service.chat(make_request("נעליים", create_run("נעליים", filters={"category": "shoes"})))
    assert status == 500 and response.error_code == "limit_exceeded"
    assert len(response.tool_executions) == 2


async def test_model_call_limit_stops_loop() -> None:
    looping = ScriptedLlm(planner=lambda r: call("search_products", {"changes": []}))
    service = AgentService(make_settings(max_tool_calls=20, max_model_calls=3), model_factory=lambda: looping)
    status, response = await service.chat(make_request("נעליים", create_run("נעליים", filters={"category": "shoes"})))
    assert status == 500 and response.error_code == "limit_exceeded"
    assert response.model_calls == 3


async def test_request_timeout() -> None:
    slow = ScriptedLlm(planner=lambda r: final("clarification"), delay_seconds=5)
    service = AgentService(make_settings(request_timeout_seconds=1.0), model_factory=lambda: slow)
    status, response = await service.chat(make_request("נעליים", create_run("נעליים")))
    assert status == 504 and response.error_code == "timeout"


async def test_disallowed_tool_is_not_executed() -> None:
    def planner(request):
        if not function_responses(request):
            return call("delete_everything", {})
        return final("clarification")

    service = AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner))
    status, response = await service.chat(make_request("נעליים", create_run("נעליים")))
    assert all(t.name != "delete_everything" for t in response.tool_executions)
    assert response.recommended_variant_ids == []


class _BlockedGemini(Gemini):
    """Simulates the NetFree HTTP 418 block observed against Vertex AI."""

    async def generate_content_async(self, llm_request, stream=False):
        raise genai_errors.ClientError(418, {"error": {"message": "blocked", "status": "BLOCKED"}})
        yield  # pragma: no cover - makes this an async generator


async def test_vertex_failure_is_explicit_without_mock_fallback(caplog: pytest.LogCaptureFixture) -> None:
    settings = make_settings(ai_mode="vertex", google_cloud_project="p")
    service = AgentService(settings, model_factory=lambda: _BlockedGemini(model="gemini-2.5-flash"))
    with caplog.at_level(logging.WARNING, logger="smartshop"):
        status, response = await service.chat(make_request("נעליים בצבע לבן", create_run("נעליים בצבע לבן")))
    model_logs = [record.model_error for record in caplog.records if hasattr(record, "model_error")]
    assert model_logs == [{"requestId": response.request_id, "httpStatus": 418, "status": "BLOCKED", "reason": None,
                           "model": settings.vertex_model, "location": settings.google_cloud_location}]
    assert all("נעליים" not in record.getMessage() for record in caplog.records if record.name.startswith("smartshop"))
    assert status == 503
    assert response.ai_mode == "vertex" and response.error_code == "model_unavailable"
    assert MOCK_LABEL not in response.message
    assert response.recommended_variant_ids == [] and response.tool_executions == []


async def test_forgotten_category_change_is_rejected_and_can_be_corrected() -> None:
    """Gemini-like failure the mock never produces: the user names a new category but the model sends
    only a preference. C# must reject it deterministically; the agent then sets the category and recovers."""
    calls: list[dict] = []

    def planner(request):
        responses = function_responses(request)
        if not responses:
            return call("search_products", {"changes": [
                {"field": "preference.feature", "op": "set", "value": "קלות", "evidence": "קלות"}]})
        name, payload = responses[-1]
        content = payload.get("structuredContent") or {}
        calls.append(content)
        if content.get("status") == "rejected" and len(calls) == 1:
            return call("search_products", {"changes": [
                {"field": "category", "op": "set", "value": "shoes", "evidence": "נעליים"},
                {"field": "preference.feature", "op": "set", "value": "קלות", "evidence": "קלות"}]})
        return final("clarification")

    run_id = create_run("נעליים קלות", filters={"category": "skirts"})
    await AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner)).chat(make_request("נעליים קלות", run_id))

    assert calls[0]["status"] == "rejected" and any("'shoes'" in error for error in calls[0]["errors"])
    assert calls[1]["status"] == "ok"
    assert calls[1]["appliedFilters"]["category"] == "shoes"
    assert calls[1]["results"] and all(item["categorySlug"] == "shoes" for item in calls[1]["results"])


async def test_repeating_the_category_mistake_is_bounded_and_shows_no_products() -> None:
    """A model that never fixes the category: every search is rejected, the run stops at the configured
    call limits, and the user gets an error response with no product IDs."""
    searches: list[dict] = []

    def planner(request):
        responses = function_responses(request)
        if responses:
            searches.append((responses[-1][1].get("structuredContent") or {}))
        return call("search_products", {"changes": [
            {"field": "preference.feature", "op": "set", "value": "קלות", "evidence": "קלות"}]})

    settings = make_settings()
    run_id = create_run("נעליים קלות", filters={"category": "skirts"})
    status, response = await AgentService(settings, model_factory=lambda: ScriptedLlm(planner=planner)).chat(
        make_request("נעליים קלות", run_id))

    assert response.response_type == "error" and response.error_code == "limit_exceeded"
    assert status >= 400
    assert searches and all(item.get("status") == "rejected" for item in searches)
    assert len(response.tool_executions) <= settings.max_tool_calls
    assert response.recommended_variant_ids == [] and response.alternative_variant_ids == []


async def test_small_talk_is_a_conversational_reply_without_tools() -> None:
    # ברכה/תודה: המודל עונה בניסוח שיחתי בלי לקרוא לכלים ובלי מזהים.
    status, response = await AgentService(make_settings()).chat(make_request("תודה רבה!", create_run("תודה רבה!")))
    assert status == 200
    assert response.response_type == "conversational" and response.message
    assert not response.tool_executions and not response.recommended_variant_ids


async def test_search_results_carry_verified_facts_for_wording() -> None:
    # העובדות לניסוח מגיעות למודל בתוצאת הכלי (בתוך מחזור ה-ADK הקיים, בלי קריאה נוספת):
    # דרגה צפויה והעדפות נתמכות/לא נתמכות לכל מוצר, totalMatches ומידע עימוד.
    seen: list[dict] = []

    def planner(request):
        responses = function_responses(request)
        if not responses:
            return call("search_products", {"changes": [
                {"field": "category", "op": "set", "value": "shoes", "evidence": "נעליים"},
                {"field": "preference.feature", "op": "set", "value": "נוחות", "evidence": "נוחות"}], "limit": 10})
        seen.append(structured(responses[-1][1]))
        return final("clarification")

    service = AgentService(make_settings(), model_factory=lambda: ScriptedLlm(planner=planner))
    status, _ = await service.chat(make_request("נעליים נוחות", create_run("נעליים נוחות")))
    assert status == 200
    result = seen[0]
    assert result["totalMatches"] >= len(result["results"]) and result["shownIncludingThisPage"] == len(result["results"])
    classic = next(item for item in result["results"] if item["name"] == "Classic Comfort")
    assert classic["expectedMatch"] == "matched" and classic["supportedPreferences"] == ["נוחות"]
    assert any(item["expectedMatch"] == "unverified" and item["unsupportedPreferences"] == ["נוחות"] for item in result["results"])
