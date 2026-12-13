"""Trusted record of what the catalog tools actually returned during one agent run.

Defense in depth only: C# re-validates everything against its own receipts. Rules mirror C#:
- exact IDs must come from the latest successful search_products, bound to the current filter version;
- alternative IDs must come from the latest find_alternatives, bound to the current filter version;
- referenced IDs (details/availability) must come from get_product_details / check_availability.
"""

from __future__ import annotations

import time
from contextvars import ContextVar
from dataclasses import dataclass, field
from typing import Any

from .schemas import ToolExecution

FINAL_ANSWER_TOOL = "submit_final_answer"


class ToolCallLimitExceeded(RuntimeError):
    pass


@dataclass
class FinalAnswer:
    response_type: str
    message: str
    exact_variant_ids: list[int]
    alternative_variant_ids: list[int]
    referenced_variant_ids: list[int] = field(default_factory=list)
    # Aligned with exact_variant_ids: a quote from that product's description or tags ("" when none).
    evidence_quotes: list[str] = field(default_factory=list)


@dataclass
class ValidationResult:
    accepted: bool
    rejected_ids: list[int]


@dataclass
class _Receipt:
    filter_version: int
    variant_ids: set[int]


@dataclass
class RunLedger:
    max_tool_calls: int
    executions: list[ToolExecution] = field(default_factory=list)
    filter_version: int = 0
    latest_search: _Receipt | None = None
    latest_alternatives: _Receipt | None = None
    referenced_ids: set[int] = field(default_factory=set)
    final_answer: FinalAnswer | None = None
    tool_calls: int = 0
    model_calls: int = 0
    _started: dict[str, float] = field(default_factory=dict)

    def begin_tool(self, call_id: str) -> None:
        self.tool_calls += 1
        if self.tool_calls > self.max_tool_calls:
            raise ToolCallLimitExceeded(f"Tool call limit of {self.max_tool_calls} exceeded.")
        self._started[call_id] = time.perf_counter()

    def record_tool(self, call_id: str, name: str, args: dict[str, Any], response: Any) -> None:
        started = self._started.pop(call_id, time.perf_counter())
        if name == FINAL_ANSWER_TOOL:
            return  # already captured as final_answer; not catalog evidence
        duration_ms = int((time.perf_counter() - started) * 1000)
        is_error = not isinstance(response, dict) or "error" in response or response.get("isError") is True
        payload = response.get("structuredContent") if isinstance(response, dict) else None

        result_count: int | None = None
        if not is_error and isinstance(payload, dict):
            result_count = self._absorb(name, payload)

        self.executions.append(
            ToolExecution(
                name=name,
                arguments=args,
                status="error" if is_error else "ok",
                result_count=result_count,
                duration_ms=duration_ms,
            )
        )

    def _absorb(self, name: str, payload: dict[str, Any]) -> int | None:
        if name == "search_products":
            if isinstance(payload.get("filterVersion"), int):
                self.filter_version = payload["filterVersion"]
            # Distinct products, each with the variants that passed every hard filter.
            results = payload.get("results") or []
            if payload.get("status") == "ok":
                variant_ids = (variant.get("variantId") for item in results for variant in item.get("variants") or [])
                self.latest_search = _Receipt(self.filter_version, _ids(variant_ids))
            return len(results)
        if name == "find_alternatives":
            alternatives = payload.get("alternatives") or []
            ids = _ids((item.get("variant") or {}).get("variantId") for item in alternatives)
            self.latest_alternatives = _Receipt(self.filter_version, ids)
            return len(alternatives)
        if name == "get_product_details":
            variant = payload.get("variant") or {}
            self.referenced_ids.update(_ids([variant.get("id")]))
            return 1 if variant else 0
        if name == "check_availability":
            self.referenced_ids.update(_ids([payload.get("variantId")]))
            return 1 if payload.get("variantId") else 0
        return None

    def validate(self, answer: FinalAnswer) -> ValidationResult:
        exact_ok = _current(self.latest_search, self.filter_version)
        alt_ok = _current(self.latest_alternatives, self.filter_version)
        rejected = [i for i in answer.exact_variant_ids if i not in exact_ok]
        rejected += [i for i in answer.alternative_variant_ids if i not in alt_ok]
        rejected += [i for i in answer.referenced_variant_ids if i not in self.referenced_ids]
        return ValidationResult(accepted=not rejected, rejected_ids=rejected)


def _current(receipt: _Receipt | None, filter_version: int) -> set[int]:
    # Results produced before the latest filter change are stale.
    return receipt.variant_ids if receipt and receipt.filter_version == filter_version else set()


def _ids(values: Any) -> set[int]:
    return {value for value in values if isinstance(value, int) and not isinstance(value, bool)}


current_ledger: ContextVar[RunLedger] = ContextVar("current_ledger")
