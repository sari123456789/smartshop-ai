"""Evidence quotes travel with their variant IDs; product-level search results authorize their variants."""

from __future__ import annotations

from app.agent_service import _evidence
from app.trust import FinalAnswer, RunLedger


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
