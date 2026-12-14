"""Runs one ADK agent execution per chat request and validates its output."""

from __future__ import annotations

import asyncio
import json
import logging
import re
import time
import uuid
from collections.abc import Callable, Iterator
from dataclasses import replace
from typing import Any

from google.adk.agents import LlmAgent, RunConfig
from google.adk.agents.invocation_context import LlmCallsLimitExceededError
from google.adk.models import BaseLlm, LlmResponse
from google.adk.models.google_llm import Gemini
from google.adk.runners import Runner
from google.adk.sessions import InMemorySessionService
from google.adk.tools import BaseTool, FunctionTool, ToolContext
from google.adk.tools.mcp_tool import McpToolset, StreamableHTTPConnectionParams
from google.genai import errors as genai_errors
from google.genai import types

from .config import ALLOWED_MCP_TOOLS, Settings
from .security import GoogleIdentityTokenProvider, IdentityTokenProvider
from .instructions import SHOPPING_ASSISTANT_INSTRUCTIONS
from .mock_model import CONTEXT_HEADER, DeterministicShoppingLlm
from .schemas import ChatRequest, ChatResponse, ErrorCode, RecommendationEvidence
from .trust import FinalAnswer, RunLedger, ToolCallLimitExceeded, current_ledger

logger = logging.getLogger("smartshop.agent")

APP_NAME = "smartshop"
USER_ID = "anonymous"
CLOSE_TIMEOUT_SECONDS = 5.0

_ERROR_MESSAGES: dict[ErrorCode, tuple[int, str]] = {
    "mcp_unavailable": (503, "שירות הקטלוג אינו זמין כרגע. נסו שוב מאוחר יותר."),
    "model_unavailable": (503, "מודל ה-AI אינו זמין כרגע. נסו שוב מאוחר יותר."),
    "limit_exceeded": (500, "לא הצלחתי להשלים את הבקשה במסגרת המגבלות. נסו לנסח אותה מחדש."),
    "timeout": (504, "הבקשה ארכה זמן רב מדי. נסו שוב."),
    "validation_failed": (502, "לא ניתן היה לאמת את התשובה מול הקטלוג, ולכן היא לא הוצגה."),
    "internal_error": (500, "אירעה שגיאה פנימית."),
}

_RESPONSE_ID_RULES: dict[str, tuple[bool, bool, bool]] = {
    # response_type: (exact, alternative, referenced) IDs required; lists not required must be empty.
    "recommendations": (True, False, False),
    "alternatives": (False, True, False),
    "product_details": (False, False, True),
    "availability": (False, False, True),
    "clarification": (False, False, False),
    "no_matches": (False, False, False),
    "out_of_scope": (False, False, False),
    "reset": (False, False, False),
    "conversational": (False, False, False),
}

RUN_ID_HEADER = "X-SmartShop-Run-Id"


def submit_final_answer(
    response_type: str,
    message: str,
    exact_variant_ids: list[int],
    alternative_variant_ids: list[int],
    referenced_variant_ids: list[int],
    evidence_quotes: list[str],
    evidence_variant_ids: list[int],
    evidence_preferences: list[str],
    tool_context: ToolContext,
) -> dict[str, Any]:
    """Submit the final answer to the user. Call exactly once, as the last step.

    Args:
      response_type: One of recommendations, alternatives, product_details, availability,
        clarification, no_matches, out_of_scope, reset.
      message: The conversational Hebrew reply (1-3 short, natural sentences; see rule 8 of the instructions).
        Product facts and counts are shown separately by the system, so do not repeat numbers or prices.
        For clarification, one short question.
      exact_variant_ids: Variant IDs from the latest search_products result.
      alternative_variant_ids: Variant IDs from find_alternatives.
      referenced_variant_ids: One variant ID from get_product_details or check_availability.
      evidence_quotes: Exact quotes from a recommended product's own description or tags, one per
        (product, preference) pair that the text supports. Pass [] when there are no soft preferences.
      evidence_variant_ids: Same length and order as evidence_quotes: the variant each quote belongs to.
      evidence_preferences: Same length and order as evidence_quotes: the preference field each quote supports,
        e.g. "preference.feature". Each preference needs its own quote; a quote proves only its own preference.
    """
    ledger = current_ledger.get()
    if ledger.final_answer is None:
        ledger.final_answer = FinalAnswer(
            response_type, message, _as_ids(exact_variant_ids), _as_ids(alternative_variant_ids), _as_ids(referenced_variant_ids),
            [str(quote) for quote in evidence_quotes or []],
            _as_ids(evidence_variant_ids),
            [str(key) for key in evidence_preferences or []],
        )
    # End the run here; the service, not the model, turns this into the HTTP response.
    tool_context.actions.skip_summarization = True
    return {"status": "received"}


async def _before_tool(tool: BaseTool, args: dict[str, Any], tool_context: ToolContext) -> None:
    current_ledger.get().begin_tool(tool_context.function_call_id or tool.name)


async def _after_tool(tool: BaseTool, args: dict[str, Any], tool_context: ToolContext, tool_response: Any) -> None:
    current_ledger.get().record_tool(tool_context.function_call_id or tool.name, tool.name, args, tool_response)


async def _before_model(callback_context: Any, llm_request: Any) -> None:
    current_ledger.get().begin_model()


async def _after_model(callback_context: Any, llm_response: LlmResponse) -> None:
    ledger = current_ledger.get()
    ledger.end_model()
    ledger.model_calls += 1
    # מדידת טוקנים (כשהמודל מחזיר usage_metadata; במודל ה-mock אין).
    usage = getattr(llm_response, "usage_metadata", None)
    if usage is not None:
        ledger.input_tokens += int(getattr(usage, "prompt_token_count", 0) or 0)
        ledger.output_tokens += int(getattr(usage, "candidates_token_count", 0) or 0)


class McpUnavailableError(RuntimeError):
    pass


async def _require_mcp_tools(toolset: McpToolset) -> None:
    """ADK logs and swallows toolset load failures; fail loudly instead of running without tools."""
    try:
        names = {tool.name for tool in await toolset.get_tools()}
    except Exception as error:  # noqa: BLE001
        raise McpUnavailableError("MCP toolset could not be loaded.") from error
    missing = set(ALLOWED_MCP_TOOLS) - names
    if missing:
        raise McpUnavailableError(f"MCP server is missing tools: {sorted(missing)}")


class AgentService:
    def __init__(
        self,
        settings: Settings,
        model_factory: Callable[[], BaseLlm] | None = None,
        identity_tokens: IdentityTokenProvider | None = None,
    ) -> None:
        self._settings = settings
        self._model_factory = model_factory or self._default_model_factory
        self._identity_tokens = identity_tokens or GoogleIdentityTokenProvider()

    async def mcp_headers(self, run_id: str) -> dict[str, str]:
        """Transport headers for MCP: the RunId (not authentication) plus, in production, a Google ID token."""
        headers = {RUN_ID_HEADER: run_id}
        if self._settings.mcp_auth_audience:
            token = await asyncio.to_thread(self._identity_tokens.get, self._settings.mcp_auth_audience)
            headers["Authorization"] = f"Bearer {token}"
        return headers

    @property
    def model_name(self) -> str:
        return self._model_factory().model

    def _default_model_factory(self) -> BaseLlm:
        if self._settings.ai_mode == "mock":
            return DeterministicShoppingLlm()
        # Vertex mode: no fallback of any kind. Failures surface as model_unavailable.
        return Gemini(model=self._settings.vertex_model)

    def _build_agent(self, toolset: McpToolset) -> LlmAgent:
        return LlmAgent(
            name="smartshop_assistant",
            model=self._model_factory(),
            instruction=SHOPPING_ASSISTANT_INSTRUCTIONS,
            tools=[toolset, FunctionTool(submit_final_answer)],
            before_tool_callback=_before_tool,
            after_tool_callback=_after_tool,
            before_model_callback=_before_model,
            after_model_callback=_after_model,
            generate_content_config=types.GenerateContentConfig(temperature=0.1),
        )

    async def chat(self, request: ChatRequest) -> tuple[int, ChatResponse]:
        request_id = request.request_id or uuid.uuid4().hex
        ledger = RunLedger(max_tool_calls=self._settings.max_tool_calls)
        try:
            headers = await self.mcp_headers(str(request.run_id))
        except Exception as error:  # noqa: BLE001 - never call MCP without the required identity
            logger.warning("Agent run %s: no MCP identity token (%s)", request_id, type(error).__name__)
            return self._error(request_id, ledger, "mcp_unavailable")
        token = current_ledger.set(ledger)
        toolset = McpToolset(
            connection_params=StreamableHTTPConnectionParams(
                url=self._settings.mcp_url,
                timeout=self._settings.mcp_timeout_seconds,
                # Trusted transport metadata: the model never sees the RunId or the ID token.
                headers=headers,
            ),
            tool_filter=list(ALLOWED_MCP_TOOLS),
        )
        runner = Runner(app_name=APP_NAME, agent=self._build_agent(toolset), session_service=InMemorySessionService())
        final_text: str | None = None
        started = time.perf_counter()
        try:
            session = await runner.session_service.create_session(app_name=APP_NAME, user_id=USER_ID)
            async with asyncio.timeout(self._settings.request_timeout_seconds):
                mcp_started = time.perf_counter()
                await _require_mcp_tools(toolset)
                ledger.mcp_load_ms = int((time.perf_counter() - mcp_started) * 1000)
                async for event in runner.run_async(
                    user_id=USER_ID,
                    session_id=session.id,
                    new_message=_user_content(request),
                    run_config=RunConfig(max_llm_calls=self._settings.max_model_calls),
                ):
                    if event.is_final_response() and event.content and event.content.parts:
                        text = "".join(part.text or "" for part in event.content.parts).strip()
                        final_text = text or final_text
            return self._build_response(request_id, ledger, final_text)
        except Exception as error:  # noqa: BLE001 - every failure becomes a controlled response
            code = _classify(error)
            logger.warning("Agent run %s failed: %s (%s)", request_id, code, type(error).__name__)
            if code == "model_unavailable" and (api_error := _model_error(error)) is not None:
                # Structured, allowlisted fields only: never the message, prompt or raw response body.
                fields = {
                    "requestId": request_id,
                    "httpStatus": api_error.code if isinstance(api_error.code, int) else None,
                    "status": _safe_token(api_error.status),
                    "reason": _error_reason(api_error),
                    "model": self._settings.vertex_model,
                    "location": self._settings.google_cloud_location,
                }
                logger.warning(
                    "Model call failed for %s: http=%s status=%s reason=%s model=%s location=%s",
                    *fields.values(),
                    extra={"model_error": fields},
                )
            return self._error(request_id, ledger, code)
        finally:
            # שורת זמנים אחת לכל תור: מספרים ושמות כלים בלבד (רשימה סגורה) - בלי טקסט משתמש, בלי ארגומנטים, בלי סודות.
            logger.info(
                "Agent run %s timings: total_ms=%d mcp_load_ms=%d model_ms=%s tools_ms=%s",
                request_id, int((time.perf_counter() - started) * 1000), ledger.mcp_load_ms, ledger.model_ms,
                [f"{execution.name}:{execution.duration_ms}" for execution in ledger.executions],
            )
            current_ledger.reset(token)
            await _close_quietly(runner, request_id)

    def _build_response(self, request_id: str, ledger: RunLedger, final_text: str | None) -> tuple[int, ChatResponse]:
        answer = ledger.final_answer
        if answer is None:
            if not final_text:
                return self._error(request_id, ledger, "internal_error")
            # Plain text without the final tool cannot authorize any product.
            answer = FinalAnswer("clarification", final_text, [], [], [])

        # מיצוי עימוד / חיפוש ריק: המודל שלח recommendations בלי אף מזהה. אם תוצאת הכלי המאומתת (ledger) מראה
        # שהחיפוש האחרון באמת החזיר רשימה ריקה - זו תשובת no_matches, לא כשל. אם החיפוש החזיר מוצרים והמודל
        # שלח רשימה ריקה - זו טעות של המודל, והיא ממשיכה להידחות כרגיל.
        if (answer.response_type == "recommendations" and not answer.exact_variant_ids and not answer.alternative_variant_ids
                and not answer.referenced_variant_ids and ledger.search_returned_nothing()):
            answer = replace(answer, response_type="no_matches", evidence_quotes=[], evidence_variant_ids=[], evidence_preferences=[])
            logger.info("Agent run %s: empty recommendations after an empty search -> no_matches", request_id)

        rule = _RESPONSE_ID_RULES.get(answer.response_type)
        validation = ledger.validate(answer)
        recovered_mode: str | None = None
        if not validation.accepted and (recovery := ledger.recover(answer)) is not None:
            # מזהים לא מורשים: התאוששות רק מתוך אסמכתה תקפה, ואז אימות מחדש כאן וב-C#.
            answer, recovered_mode = recovery.answer, recovery.mode
            validation = ledger.validate(answer)
            logger.warning("Agent run %s: unauthorized ids recovered mode=%s dropped=%d kept=%d",
                           request_id, recovery.mode, recovery.dropped, len(answer.exact_variant_ids) + len(answer.alternative_variant_ids))
        consistent = rule is not None and (
            bool(answer.exact_variant_ids) == rule[0]
            and bool(answer.alternative_variant_ids) == rule[1]
            and (len(answer.referenced_variant_ids) == 1 if rule[2] else not answer.referenced_variant_ids)
        )
        needs_message = answer.response_type == "clarification"
        if not validation.accepted or not consistent or (needs_message and not answer.message.strip()):
            logger.warning(
                "Agent run %s rejected: type=%s rejected_ids=%s",
                request_id, answer.response_type, validation.rejected_ids,
            )
            return self._error(request_id, ledger, "validation_failed")

        return 200, ChatResponse(
            request_id=request_id,
            ai_mode=self._settings.ai_mode,
            response_type=answer.response_type,  # type: ignore[arg-type]
            message=answer.message.strip(),
            recommended_variant_ids=_dedupe(answer.exact_variant_ids),
            alternative_variant_ids=_dedupe(answer.alternative_variant_ids),
            referenced_variant_ids=_dedupe(answer.referenced_variant_ids),
            recommendation_evidence=_evidence(answer),
            tool_executions=ledger.executions,
            model_calls=ledger.model_calls,
            input_tokens=ledger.input_tokens,
            output_tokens=ledger.output_tokens,
            ids_recovered=recovered_mode,
            model_ms=sum(ledger.model_ms),
            tool_ms=sum(execution.duration_ms for execution in ledger.executions),
            mcp_load_ms=ledger.mcp_load_ms,
        )

    def _error(self, request_id: str, ledger: RunLedger, code: ErrorCode) -> tuple[int, ChatResponse]:
        status, message = _ERROR_MESSAGES[code]
        return status, ChatResponse(
            request_id=request_id,
            ai_mode=self._settings.ai_mode,
            response_type="error",
            message=message,
            error_code=code,
            tool_executions=ledger.executions,
            model_calls=ledger.model_calls,
        )


def _user_content(request: ChatRequest) -> types.Content:
    """Read-only context from C# followed by the raw user message (evidence must match it verbatim)."""
    context = request.context.model_dump(mode="json", by_alias=True)
    return types.Content(role="user", parts=[
        types.Part(text=CONTEXT_HEADER + json.dumps(context, ensure_ascii=False)),
        types.Part(text=request.message),
    ])


def _as_ids(values: Any) -> list[Any]:
    """מזהים מהמודל: Gemini שולח לפעמים מספרים כמחרוזת ("17"). מחרוזת של ספרות בלבד הופכת למספר;
    כל ערך אחר נשאר כפי שהוא, כך שהאימות מול ה-receipts ממשיך לדחות אותו. (זה היה שורש ה-502 "productId/variantId":
    המזהים נדחו כי היו מחרוזות, לא בהכרח כי היו שגויים.)"""
    result: list[Any] = []
    for value in values or []:
        if isinstance(value, str) and value.strip().isdigit():
            result.append(int(value.strip()))
        elif isinstance(value, float) and value.is_integer():
            result.append(int(value))
        else:
            result.append(value)
    return result


def _dedupe(ids: list[int]) -> list[int]:
    return list(dict.fromkeys(ids))


def _evidence(answer: FinalAnswer) -> list[RecommendationEvidence]:
    """Builds explicit {variant_id, preference_key, quote} entries; C# decides whether each is real evidence.

    עם evidence_variant_ids: שלישיות לפי אינדקס (רשימות באורך שונה - נלקח רק החלק המשותף, בלי הזזה).
    בלי evidence_variant_ids (פורמט v4): הציטוט מותאם ל-exact_variant_ids לפי מיקום, ללא מפתח העדפה.
    """
    if answer.evidence_variant_ids:
        keys = answer.evidence_preferences + [""] * (len(answer.evidence_quotes) - len(answer.evidence_preferences))
        triples = zip(answer.evidence_variant_ids, keys, answer.evidence_quotes)
    else:
        triples = ((variant_id, "", quote) for variant_id, quote in zip(answer.exact_variant_ids, answer.evidence_quotes))
    return [RecommendationEvidence(variant_id=variant_id, quote=quote.strip()[:200], preference_key=(key or "").strip()[:64] or None)
            for variant_id, key, quote in triples if isinstance(quote, str) and quote.strip()]


def _walk(error: BaseException) -> Iterator[BaseException]:
    seen: set[int] = set()
    stack = [error]
    while stack:
        current = stack.pop()
        if id(current) in seen:
            continue
        seen.add(id(current))
        yield current
        if isinstance(current, BaseExceptionGroup):
            stack.extend(current.exceptions)
        for linked in (current.__cause__, current.__context__):
            if linked is not None:
                stack.append(linked)


def _classify(error: BaseException) -> ErrorCode:
    chain = list(_walk(error))
    if isinstance(error, TimeoutError):
        return "timeout"
    if isinstance(error, McpUnavailableError):
        return "mcp_unavailable"
    if any(isinstance(e, (ToolCallLimitExceeded, LlmCallsLimitExceededError)) for e in chain):
        return "limit_exceeded"
    if any(isinstance(e, genai_errors.APIError) for e in chain) or any(
        type(e).__module__.startswith("google.auth") for e in chain
    ):
        return "model_unavailable"
    if any(isinstance(e, (ConnectionError, OSError)) or "connect" in type(e).__name__.lower() for e in chain):
        return "mcp_unavailable"
    if any(isinstance(e, TimeoutError) for e in chain):
        return "timeout"
    return "internal_error"


_SAFE_TOKEN = re.compile(r"^[A-Za-z0-9_.\-]{1,64}$")


def _safe_token(value: Any) -> str | None:
    """Enum-like identifiers only (PERMISSION_DENIED, IAM_PERMISSION_DENIED); anything else is dropped."""
    return value if isinstance(value, str) and _SAFE_TOKEN.match(value) else None


def _model_error(error: BaseException) -> genai_errors.APIError | None:
    return next((e for e in _walk(error) if isinstance(e, genai_errors.APIError)), None)


def _error_reason(error: genai_errors.APIError) -> str | None:
    """google.rpc.ErrorInfo.reason from the error details, e.g. SERVICE_DISABLED or IAM_PERMISSION_DENIED."""
    details = error.details.get("error", error.details) if isinstance(error.details, dict) else None
    entries = details.get("details") if isinstance(details, dict) else None
    for entry in entries if isinstance(entries, list) else []:
        if isinstance(entry, dict) and str(entry.get("@type", "")).endswith("google.rpc.ErrorInfo"):
            return _safe_token(entry.get("reason"))
    return None


async def _close_quietly(runner: Runner, request_id: str) -> None:
    try:
        async with asyncio.timeout(CLOSE_TIMEOUT_SECONDS):
            await runner.close()
    except Exception as error:  # noqa: BLE001 - cleanup must never mask the response
        logger.warning("Agent run %s cleanup failed: %s", request_id, type(error).__name__)
