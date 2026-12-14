"""Trusted record of what the catalog tools actually returned during one agent run.

Defense in depth only: C# re-validates everything against its own receipts. Rules mirror C#:
- exact IDs must come from the latest successful search_products, bound to the current filter version;
- alternative IDs must come from the latest find_alternatives, bound to the current filter version;
- referenced IDs (details/availability) must come from get_product_details / check_availability.
"""

from __future__ import annotations

import time
from contextvars import ContextVar
from dataclasses import dataclass, field, replace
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
    # ציטוטים מטקסט המוצר. עם evidence_variant_ids/evidence_preferences - שלישיות מפורשות לפי אינדקס;
    # בלעדיהם (פורמט v4) - מותאמים ל-exact_variant_ids לפי מיקום.
    evidence_quotes: list[str] = field(default_factory=list)
    evidence_variant_ids: list[int] = field(default_factory=list)
    evidence_preferences: list[str] = field(default_factory=list)


@dataclass
class ValidationResult:
    accepted: bool
    rejected_ids: list[int]


@dataclass
class _Receipt:
    filter_version: int
    variant_ids: set[int]
    # הווריאנט הראשון של כל מוצר, בסדר שהכלי החזיר (סדר הדירוג). משמש רק להתאוששות (recover) -
    # כך שמוצר חלופי נלקח תמיד מתוך אסמכתה תקפה ובסדר שהשרת קבע, לא מבחירה חופשית.
    ordered_primary: list[int] = field(default_factory=list)


@dataclass
class Recovery:
    """תוצאת התאוששות ממזהים לא מורשים: התשובה המתוקנת והמצב (dropped / substituted)."""
    answer: FinalAnswer
    mode: str
    dropped: int


# כמה מוצרים להציג כשכל המזהים של המודל נפסלו ומחליפים אותם במוצרים מהאסמכתה (כמו עמוד ברירת המחדל).
MAX_SUBSTITUTED = 5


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
    # שימוש בטוקנים לאורך כל התור (סכום כל הקריאות למודל), ללוג המדדים ב-C#.
    input_tokens: int = 0
    output_tokens: int = 0
    # מדידות זמן (מילישניות) לאבחון Timeout: כל קריאה למודל בנפרד, וטעינת רשימת הכלי MCP. בלי תוכן.
    model_ms: list[int] = field(default_factory=list)
    mcp_load_ms: int = 0
    _model_started: float | None = None
    _started: dict[str, float] = field(default_factory=dict)

    def begin_model(self) -> None:
        self._model_started = time.perf_counter()

    def end_model(self) -> None:
        if self._model_started is not None:
            self.model_ms.append(int((time.perf_counter() - self._model_started) * 1000))
            self._model_started = None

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
                primary = [(item.get("variants") or [{}])[0].get("variantId") for item in results]
                self.latest_search = _Receipt(self.filter_version, _ids(variant_ids), _ordered_ids(primary))
            return len(results)
        if name == "find_alternatives":
            alternatives = payload.get("alternatives") or []
            ids = _ids((item.get("variant") or {}).get("variantId") for item in alternatives)
            # וריאנט ראשון לכל מוצר (חלופות מוחזרות ברמת וריאנט; C# מקבץ אותן לכרטיס אחד למוצר).
            seen: set[Any] = set()
            primary = []
            for item in alternatives:
                variant = item.get("variant") or {}
                if variant.get("productId") not in seen:
                    seen.add(variant.get("productId"))
                    primary.append(variant.get("variantId"))
            self.latest_alternatives = _Receipt(self.filter_version, ids, _ordered_ids(primary))
            return len(alternatives)
        if name == "get_product_details":
            variant = payload.get("variant") or {}
            self.referenced_ids.update(_ids([variant.get("id")]))
            return 1 if variant else 0
        if name == "check_availability":
            self.referenced_ids.update(_ids([payload.get("variantId")]))
            return 1 if payload.get("variantId") else 0
        return None

    def search_returned_nothing(self) -> bool:
        """True רק כשהחיפוש התקף האחרון בתור (status=ok, אותה גרסת מסננים) החזיר רשימה ריקה בפועל.
        זו עובדה מתוצאת הכלי - לא מה שהמודל טוען - ולכן מבחינה בין מיצוי עימוד אמיתי לבין רשימה ריקה שהמודל יצר בטעות."""
        receipt = self.latest_search
        return receipt is not None and receipt.filter_version == self.filter_version and not receipt.variant_ids

    def validate(self, answer: FinalAnswer) -> ValidationResult:
        exact_ok = _current(self.latest_search, self.filter_version)
        alt_ok = _current(self.latest_alternatives, self.filter_version)
        rejected = [i for i in answer.exact_variant_ids if i not in exact_ok]
        rejected += [i for i in answer.alternative_variant_ids if i not in alt_ok]
        rejected += [i for i in answer.referenced_variant_ids if i not in self.referenced_ids]
        return ValidationResult(accepted=not rejected, rejected_ids=rejected)


    def recover(self, answer: FinalAnswer) -> Recovery | None:
        """התאוששות בטוחה כשהמודל שלח מזהים שאינם באסמכתה התקפה (שורש ה-502 בקבלת v6).

        - חלק מהמזהים מורשים: מסירים רק את הלא-מורשים (dropped). הראיות של המזהים שהוסרו נמחקות גם הן.
        - כל המזהים נפסלו: מחליפים במוצרים מתוך האסמכתה התקפה האחרונה, בסדר שהשרת דירג (substituted).
        - אין אסמכתה תקפה, או שמדובר במזהה של פרטי מוצר/זמינות: אין התאוששות - הדחייה נשארת.
        התוצאה עדיין עוברת את validate() כאן ואת כל האימות ב-C#; C# גם מציג Fallback במקום הטקסט של המודל,
        כי הטקסט נכתב על מוצרים אחרים."""
        if answer.referenced_variant_ids:
            return None
        if answer.response_type == "recommendations":
            receipt, chosen = self.latest_search, answer.exact_variant_ids
        elif answer.response_type == "alternatives":
            receipt, chosen = self.latest_alternatives, answer.alternative_variant_ids
        else:
            return None
        allowed = _current(receipt, self.filter_version)
        if not allowed:
            return None
        kept = [variant_id for variant_id in chosen if variant_id in allowed]
        mode = "dropped"
        if not kept:
            kept = [variant_id for variant_id in receipt.ordered_primary if variant_id in allowed][:MAX_SUBSTITUTED]
            mode = "substituted"
        if not kept:
            return None
        keep = set(kept)
        pairs = [(v, k, q) for v, k, q in zip(answer.evidence_variant_ids, answer.evidence_preferences, answer.evidence_quotes) if v in keep]
        recovered = replace(
            answer,
            exact_variant_ids=kept if answer.response_type == "recommendations" else [],
            alternative_variant_ids=kept if answer.response_type == "alternatives" else [],
            evidence_variant_ids=[v for v, _, _ in pairs],
            evidence_preferences=[k for _, k, _ in pairs],
            evidence_quotes=[q for _, _, q in pairs] if answer.evidence_variant_ids else [],
        )
        return Recovery(recovered, mode, len(chosen) - len([v for v in chosen if v in keep]))


def _ordered_ids(values: Any) -> list[int]:
    return [value for value in values if isinstance(value, int) and not isinstance(value, bool)]


def _current(receipt: _Receipt | None, filter_version: int) -> set[int]:
    # Results produced before the latest filter change are stale.
    return receipt.variant_ids if receipt and receipt.filter_version == filter_version else set()


def _ids(values: Any) -> set[int]:
    return {value for value in values if isinstance(value, int) and not isinstance(value, bool)}


current_ledger: ContextVar[RunLedger] = ContextVar("current_ledger")
