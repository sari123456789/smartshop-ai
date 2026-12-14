"""Full stack: C# Chat API -> Python FastAPI -> ADK -> C# MCP -> PostgreSQL -> validated C# response.

Uses the deterministic mock model, so these tests prove state handling, provenance and validation,
not Gemini's understanding of Hebrew.
"""

from __future__ import annotations

import uuid

import httpx
import pytest

from tests.conftest import BACKEND_URL, requires_full_stack

pytestmark = [pytest.mark.integration, requires_full_stack]

SEARCH = "אני מחפשת נעליים בצבע לבן במידה 38 עד 300 שקל"


class Conversation:
    def __init__(self) -> None:
        self.http = httpx.Client(base_url=BACKEND_URL, timeout=60.0)
        created = self.http.post("/api/sessions")
        assert created.status_code == 201
        body = created.json()
        self.session_id = body["sessionId"]
        self.token = body["sessionToken"]

    def say(self, message: str, token: str | None = None, **extra) -> httpx.Response:
        return self.http.post("/api/chat", json={"sessionId": self.session_id, "message": message, **extra},
                              headers={"X-Session-Token": token if token is not None else self.token})

    def ok(self, message: str, **extra) -> dict:
        response = self.say(message, **extra)
        assert response.status_code == 200, response.text
        return response.json()

    def state(self, token: str | None = None) -> httpx.Response:
        return self.http.get(f"/api/sessions/{self.session_id}",
                             headers={"X-Session-Token": token if token is not None else self.token})


def filters(body: dict) -> dict:
    applied = body["appliedFilters"]
    # categories / allCategories הם מקור האמת להיקף; category הוא שדה תאימות לקטגוריה יחידה - חייבים להסכים.
    if applied.get("category"):
        assert applied.get("categories") == [applied["category"]] and not applied.get("allCategories")
    return {key: value for key, value in applied.items() if value is not None and key not in ("categories", "allCategories")}


def test_initial_search_returns_verified_cards_and_mock_label() -> None:
    body = Conversation().ok(SEARCH)
    assert body["responseType"] == "recommendations"
    assert body["aiMode"] == "mock" and body["message"].startswith("[מצב בדיקה")
    assert filters(body) == {"category": "shoes", "color": "white", "size": "38", "maxPrice": 300}
    assert body["products"] and body["alternatives"] == []
    for card in body["products"]:
        assert card["color"] == "לבן" and card["size"] == "38" and card["price"] <= 300
    # No internal traces or transport metadata in the public contract.
    assert not {"toolExecutions", "runId", "modelCalls"} & set(body)


def test_follow_ups_change_only_the_requested_filter() -> None:
    conversation = Conversation()
    conversation.ok(SEARCH)

    color = conversation.ok("ובשחור?")
    assert filters(color) == {"category": "shoes", "color": "black", "size": "38", "maxPrice": 300}

    budget = conversation.ok("ומה עד 400 שקל?")
    assert filters(budget) == {"category": "shoes", "color": "black", "size": "38", "maxPrice": 400}

    cleared = conversation.ok("לא משנה הצבע")
    assert filters(cleared) == {"category": "shoes", "size": "38", "maxPrice": 400}
    assert {card["color"] for card in cleared["products"]} >= {"לבן"}

    state = conversation.state().json()
    assert state["version"] == 4 and len(state["messages"]) == 8


def test_details_and_availability_use_positions_from_the_previous_answer() -> None:
    conversation = Conversation()
    first = conversation.ok(SEARCH)
    second_card = first["products"][1]

    details = conversation.ok("פרטים על מוצר 2")
    assert details["responseType"] == "product_details"
    assert details["products"][0]["variantId"] == second_card["variantId"]

    availability = conversation.ok("האם מוצר 1 במלאי?")
    assert availability["responseType"] == "availability"
    assert availability["products"][0]["variantId"] == first["products"][0]["variantId"]


def test_explicit_reset_starts_a_new_search() -> None:
    conversation = Conversation()
    conversation.ok(SEARCH)

    reset = conversation.ok("בואי נעשה חיפוש חדש")
    assert reset["responseType"] == "reset"
    assert filters(reset) == {}
    assert conversation.state().json()["lastResults"] == []

    shirts = conversation.ok("חיפוש חדש: חולצות")
    assert filters(shirts) == {"category": "shirts"}


def test_empty_results_are_reported_without_products() -> None:
    body = Conversation().ok("נעליים אדומות במידה 38 עד 100 שקל")
    assert body["responseType"] == "no_matches"
    assert body["products"] == [] and body["alternatives"] == []


def test_price_alternatives_are_labeled_separately() -> None:
    body = Conversation().ok("נעליים בצבע לבן במידה 38 עד 200 שקל")
    assert body["responseType"] == "alternatives"
    assert body["products"] == [] and body["alternatives"]
    assert filters(body)["maxPrice"] == 200
    for card in body["alternatives"]:
        assert 200 < card["price"] <= 220 and card["difference"]


def test_sessions_are_isolated_by_owner_token() -> None:
    owner, intruder = Conversation(), Conversation()
    owner.ok(SEARCH)

    assert owner.state(token=intruder.token).status_code == 404
    assert owner.state(token="").status_code == 404
    assert owner.say("ובשחור?", token=intruder.token).status_code == 404
    unknown = owner.http.get(f"/api/sessions/{uuid.uuid4()}", headers={"X-Session-Token": owner.token})
    assert unknown.status_code == 404
    assert owner.state().json()["version"] == 1


def test_oversized_input_is_rejected_before_any_run() -> None:
    conversation = Conversation()
    assert conversation.say("א" * 1001).status_code == 400
    assert conversation.state().json()["version"] == 0


WALKING = "אני מחפשת נעליים נוחות להליכה במידה 38 עד 300 שקל"


def test_semantic_preferences_rank_within_hard_filters_and_persist() -> None:
    conversation = Conversation()

    first = conversation.ok(WALKING)
    # Verified matches are recommendations, the rest alternatives; both satisfy every hard filter.
    assert first["responseType"] in ("recommendations", "alternatives")
    assert first["appliedPreferences"] == {"feature": "נוחות להליכה"}
    assert filters(first) == {"category": "shoes", "size": "38", "maxPrice": 300}
    assert first["products"] or first["alternatives"]
    for card in first["products"] + first["alternatives"]:
        assert card["size"] == "38" and card["price"] <= 300

    follow_up = conversation.ok("ובשחור?")
    assert follow_up["appliedPreferences"] == {"feature": "נוחות להליכה"}
    assert filters(follow_up) == {"category": "shoes", "color": "black", "size": "38", "maxPrice": 300}

    cleared = conversation.ok("בלי העדפות")
    assert cleared["appliedPreferences"] == {}
    assert filters(cleared) == {"category": "shoes", "color": "black", "size": "38", "maxPrice": 300}

    conversation.ok("משהו אלגנטי")
    reset = conversation.ok("חיפוש חדש")
    assert reset["responseType"] == "reset"
    assert reset["appliedPreferences"] == {} and filters(reset) == {}


def test_switching_category_starts_a_new_search_instead_of_returning_nothing() -> None:
    conversation = Conversation()
    first = conversation.ok("נעליים נוחות להליכה")
    assert first["appliedPreferences"]

    second = conversation.ok("חצאית")

    assert second["responseType"] == "recommendations"
    assert filters(second) == {"category": "skirts"}
    assert not second["appliedPreferences"]
    assert second["products"] and all(card["category"] == "חצאיות" for card in second["products"])


def test_soft_preference_cards_are_labelled_by_verified_evidence() -> None:
    body = Conversation().ok("נעליים נוחות")
    assert body["products"] or body["alternatives"]
    # Recommendations carry verified catalog evidence; everything else is an alternative without that claim.
    assert all(card["preferenceMatch"] == "matched" and card["matchReason"] for card in body["products"])
    assert all(card["preferenceMatch"] == "unverified" and not card["matchReason"] for card in body["alternatives"])
    assert "כל הדרישות" not in body["message"]


def test_show_more_pages_through_the_search_without_repeats() -> None:
    # עימוד מלא דרך כל השכבות: "עוד" (intent=more) לא חוזר על מוצר שכבר הוצג, וההודעה מציינת X מתוך Y.
    chat = Conversation()
    seen: list[int] = []
    body = chat.ok("נעליים")
    seen += [card["productId"] for card in body["products"] + body["alternatives"]]
    # "X מתוך Y" הוא עובדה נפרדת לממשק, לא חלק מהטקסט השיחתי.
    summary = body["resultSummary"]
    assert summary["shown"] == len(seen) and summary["total"] >= summary["shown"]
    assert body["messageSource"] == "model"
    for _ in range(2):
        body = chat.ok("תראה לי עוד")
        page = [card["productId"] for card in body["products"] + body["alternatives"]]
        if not page:
            assert body["responseType"] == "no_matches" and body["resultSummary"]["hasMore"] is False
            break
        assert not set(page) & set(seen)
        seen += page


def test_thanks_gets_a_conversational_reply_and_keeps_the_results() -> None:
    chat = Conversation()
    chat.ok("נעליים")
    body = chat.ok("תודה רבה!")
    assert body["responseType"] == "conversational" and body["messageSource"] == "model"
    assert body["products"] == [] and len(chat.state().json()["lastResults"]) > 0
