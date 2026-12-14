"""Evidence quotes travel with their variant IDs; product-level search results authorize their variants."""

from __future__ import annotations

from app.agent_service import AgentService, _as_ids, _evidence
from app.trust import FinalAnswer, RunLedger
from tests.conftest import make_settings


def test_quotes_are_paired_with_recommended_variants_by_position() -> None:
    answer = FinalAnswer("recommendations", "m", [11, 12, 13], [], [], ["נוחות", "", "  רכות ונוחות  "])

    evidence = _evidence(answer)

    assert [(item.variant_id, item.quote) for item in evidence] == [(11, "נוחות"), (13, "רכות ונוחות")]


def test_missing_or_extra_quotes_never_shift_to_another_variant() -> None:
    assert [item.variant_id for item in _evidence(FinalAnswer("recommendations", "m", [1, 2], [], [], ["a"]))] == [1]
    assert [item.variant_id for item in _evidence(FinalAnswer("recommendations", "m", [1], [], [], ["a", "b"]))] == [1]
    assert _evidence(FinalAnswer("recommendations", "m", [1], [], [])) == []


def test_ledger_authorizes_every_variant_of_returned_products() -> None:
    ledger = RunLedger(max_tool_calls=8)
    ledger.record_tool("1", "search_products", {}, {"structuredContent": {
        "status": "ok", "filterVersion": 1,
        "results": [{"productId": 1, "variants": [{"variantId": 10}, {"variantId": 11}]},
                    {"productId": 2, "variants": [{"variantId": 20}]}]}})

    assert ledger.validate(FinalAnswer("recommendations", "m", [11, 20], [])).accepted
    assert ledger.validate(FinalAnswer("recommendations", "m", [1], [])).rejected_ids == [1]  # a product ID is not a variant ID


def test_explicit_triples_carry_their_preference_key() -> None:
    # שלישיות מפורשות: לכל ציטוט מוצר והעדפה משלו (C# בודק כל העדפה בנפרד).
    answer = FinalAnswer("recommendations", "m", [11, 12], [], [], ["נוחות", "קל משקל", ""],
                         [11, 12, 12], ["preference.feature", "preference.style", "preference.feature"])

    evidence = _evidence(answer)

    assert [(item.variant_id, item.preference_key, item.quote) for item in evidence] == [
        (11, "preference.feature", "נוחות"), (12, "preference.style", "קל משקל")]


def test_triples_with_mismatched_lengths_never_shift() -> None:
    # רשימות באורך שונה: רק החלק המשותף, ציטוט לעולם לא "זז" למוצר או להעדפה אחרים.
    answer = FinalAnswer("recommendations", "m", [1, 2], [], [], ["a", "b"], [1], ["preference.feature", "preference.style"])
    assert [(item.variant_id, item.quote) for item in _evidence(answer)] == [(1, "a")]
    missing_key = FinalAnswer("recommendations", "m", [1], [], [], ["a"], [1], [])
    assert _evidence(missing_key)[0].preference_key is None


def test_v4_positional_quotes_have_no_preference_key() -> None:
    assert _evidence(FinalAnswer("recommendations", "m", [5], [], [], ["נוחות"]))[0].preference_key is None


# ---- מזהים כמחרוזת ומיצוי עימוד (שורשי ה-502 שנמצאו מול Gemini) ----


def _ledger_with_search(ids: list[int]) -> RunLedger:
    ledger = RunLedger(max_tool_calls=8)
    ledger.record_tool("1", "search_products", {}, {"structuredContent": {
        "status": "ok", "filterVersion": 1, "results": [{"productId": 100 + i, "variants": [{"variantId": i}]} for i in ids]}})
    return ledger


def test_numeric_strings_become_ids_and_anything_else_stays_invalid() -> None:
    assert _as_ids(["17", 3, " 21 ", 4.0]) == [17, 3, 21, 4]
    assert _as_ids(["abc", None]) == ["abc", None]


def test_string_ids_of_returned_variants_are_accepted() -> None:
    ledger = _ledger_with_search([17, 21])
    assert ledger.validate(FinalAnswer("recommendations", "m", _as_ids(["17", "21"]), [])).accepted
    # מזהה מוצר (productId) נשאר נדחה גם אחרי ההמרה - האימות לא הוחלש.
    assert ledger.validate(FinalAnswer("recommendations", "m", _as_ids(["117"]), [])).rejected_ids == [117]


def test_empty_recommendations_after_a_truly_empty_search_become_no_matches() -> None:
    ledger = _ledger_with_search([])
    ledger.final_answer = FinalAnswer("recommendations", "כבר ראית את כל האפשרויות בחיפוש הזה.", [], [])
    status, response = AgentService(make_settings())._build_response("r1", ledger, None)
    assert status == 200 and response.response_type == "no_matches"
    assert response.message == "כבר ראית את כל האפשרויות בחיפוש הזה."


def test_empty_recommendations_when_the_search_returned_products_are_still_rejected() -> None:
    ledger = _ledger_with_search([5, 6])
    ledger.final_answer = FinalAnswer("recommendations", "m", [], [])
    status, response = AgentService(make_settings())._build_response("r1", ledger, None)
    assert response.error_code == "validation_failed"


# ---- התאוששות בטוחה ממזהים לא מורשים (במקום 502) ----

def test_unauthorized_ids_are_dropped_and_the_rest_kept() -> None:
    ledger = _ledger_with_search([5, 6])
    ledger.final_answer = FinalAnswer("recommendations", "m", [5, 99], [], [], ["נוחות", "קלות"], [5, 99], ["preference.feature", "preference.style"])
    status, response = AgentService(make_settings())._build_response("r1", ledger, None)
    assert status == 200 and response.recommended_variant_ids == [5]
    assert response.ids_recovered == "dropped"
    # הראיה של המזהה שהוסר לא עוברת הלאה.
    assert [(item.variant_id, item.quote) for item in response.recommendation_evidence] == [(5, "נוחות")]


def test_when_every_id_is_unauthorized_products_come_only_from_the_valid_receipt() -> None:
    ledger = _ledger_with_search([7, 5, 6])
    ledger.final_answer = FinalAnswer("recommendations", "m", [61, 62], [], [], ["x"], [61], ["preference.feature"])
    status, response = AgentService(make_settings())._build_response("r1", ledger, None)
    assert status == 200 and response.ids_recovered == "substituted"
    assert response.recommended_variant_ids == [7, 5, 6]   # בסדר שהשרת דירג, לא בחירה חופשית
    assert response.recommendation_evidence == []


def test_no_recovery_without_a_valid_receipt_or_for_referenced_ids() -> None:
    no_search = RunLedger(max_tool_calls=8)
    no_search.final_answer = FinalAnswer("recommendations", "m", [61], [])
    assert AgentService(make_settings())._build_response("r1", no_search, None)[1].error_code == "validation_failed"

    details = _ledger_with_search([5])
    details.final_answer = FinalAnswer("product_details", "m", [], [], [61])
    assert AgentService(make_settings())._build_response("r1", details, None)[1].error_code == "validation_failed"


def test_stale_receipt_is_not_used_for_recovery() -> None:
    ledger = _ledger_with_search([5, 6])
    ledger.filter_version = 2   # המסננים השתנו אחרי החיפוש: האסמכתה ישנה
    ledger.final_answer = FinalAnswer("recommendations", "m", [61], [])
    assert AgentService(make_settings())._build_response("r1", ledger, None)[1].error_code == "validation_failed"


def test_alternatives_recovery_uses_one_variant_per_product() -> None:
    ledger = RunLedger(max_tool_calls=8)
    ledger.record_tool("1", "find_alternatives", {}, {"structuredContent": {"status": "ok", "alternatives": [
        {"variant": {"variantId": 11, "productId": 1}}, {"variant": {"variantId": 12, "productId": 1}},
        {"variant": {"variantId": 21, "productId": 2}}]}})
    ledger.final_answer = FinalAnswer("alternatives", "m", [], [99])
    status, response = AgentService(make_settings())._build_response("r1", ledger, None)
    assert status == 200 and response.alternative_variant_ids == [11, 21] and response.ids_recovered == "substituted"


def test_model_call_durations_are_measured_without_content() -> None:
    ledger = RunLedger(max_tool_calls=8)
    ledger.begin_model()
    ledger.end_model()
    ledger.end_model()   # סיום בלי התחלה לא נספר
    assert len(ledger.model_ms) == 1 and ledger.model_ms[0] >= 0


def test_filter_state_accepts_multi_category_context_and_old_context() -> None:
    # חוזה C# -> Python: הקשר מ-C# החדש (categories / allCategories) ומ-C# הישן (category בלבד) מתקבלים;
    # שדה לא מוכר עדיין נדחה (extra="forbid").
    from pydantic import ValidationError
    from app.schemas import FilterState
    new = FilterState.model_validate({"categories": ["coats", "shoes"], "allCategories": False, "category": None, "color": "black"})
    assert new.categories == ["coats", "shoes"] and new.category is None
    assert FilterState.model_validate({"category": "shoes"}).categories is None
    try:
        FilterState.model_validate({"category": "shoes", "unexpected": 1})
        raise AssertionError("unknown field accepted")
    except ValidationError:
        pass
