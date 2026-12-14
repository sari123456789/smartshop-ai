"""Internal request/response contracts between the C# backend and the AI service (camelCase on the wire)."""

from __future__ import annotations

import uuid
from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field, field_validator
from pydantic.alias_generators import to_camel

ResponseType = Literal[
    "recommendations",
    "alternatives",
    "product_details",
    "availability",
    "clarification",
    "no_matches",
    "out_of_scope",
    "reset",
    "conversational",
    "error",
]
ErrorCode = Literal[
    "mcp_unavailable",
    "model_unavailable",
    "limit_exceeded",
    "timeout",
    "validation_failed",
    "internal_error",
]

# Hard upper bound enforced by the schema; the configurable limit is checked in the route.
ABSOLUTE_MAX_INPUT_CHARS = 10_000
MAX_HISTORY_MESSAGES = 10
MAX_PREVIOUS_RESULTS = 20


class CamelModel(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, populate_by_name=True, extra="forbid")


class FilterState(CamelModel):
    """Approved hard filters owned by C#. Read-only context for the model."""

    category: str | None = None
    # היקף הקטגוריות (מקור האמת ב-C#): קבוצת סוגי מוצרים, או חיפוש מפורש בכל הקטלוג.
    # category נשאר לתאימות ומתמלא רק כשיש קטגוריה אחת. ברירות המחדל שומרות על תאימות לבקשות מ-C# ישן.
    categories: list[str] | None = None
    all_categories: bool = False
    color: str | None = None
    size: str | None = None
    size_type: str | None = None
    size_system: str | None = None
    target_audience: str | None = None
    min_price: float | None = None
    max_price: float | None = None


class HistoryMessage(CamelModel):
    role: Literal["user", "assistant"]
    content: str = Field(max_length=500)


class ResultReference(CamelModel):
    position: int = Field(ge=1)
    name: str = Field(max_length=200)
    color: str = Field(max_length=60)
    size: str = Field(max_length=30)
    kind: Literal["exact", "alternative"]


class AgentContext(CamelModel):
    approved_filters: FilterState = Field(default_factory=FilterState)
    preferences: dict[str, str] = Field(default_factory=dict, max_length=10)
    history: list[HistoryMessage] = Field(default_factory=list, max_length=MAX_HISTORY_MESSAGES)
    previous_results: list[ResultReference] = Field(default_factory=list, max_length=MAX_PREVIOUS_RESULTS)
    pending_clarification: str | None = Field(default=None, max_length=300)


class ChatRequest(CamelModel):
    request_id: str | None = Field(default=None, max_length=64)
    # Issued by C#; forwarded to MCP as a transport header and never shown to the model.
    run_id: uuid.UUID
    message: str = Field(min_length=1, max_length=ABSOLUTE_MAX_INPUT_CHARS)
    context: AgentContext = Field(default_factory=AgentContext)

    @field_validator("message")
    @classmethod
    def message_not_blank(cls, value: str) -> str:
        value = value.strip()
        if not value:
            raise ValueError("message must not be blank")
        return value


class ToolExecution(CamelModel):
    """Internal metadata about one tool call made during the agent run."""

    name: str
    arguments: dict[str, Any]
    status: Literal["ok", "error", "blocked"]
    result_count: int | None = None
    duration_ms: int


class RecommendationEvidence(CamelModel):
    """Model-proposed quote from the recommended product's own catalog text; C# verifies it."""

    variant_id: int
    quote: str = Field(max_length=200)
    # איזו העדפה הציטוט אמור להוכיח (למשל "preference.feature"); None = פורמט ישן.
    preference_key: str | None = Field(default=None, max_length=64)


class ChatResponse(CamelModel):
    """Provisional decision. C# re-validates every ID and renders the user-facing facts."""

    request_id: str
    ai_mode: Literal["mock", "vertex"]
    response_type: ResponseType
    message: str
    recommended_variant_ids: list[int] = Field(default_factory=list)
    alternative_variant_ids: list[int] = Field(default_factory=list)
    referenced_variant_ids: list[int] = Field(default_factory=list)
    recommendation_evidence: list[RecommendationEvidence] = Field(default_factory=list)
    error_code: ErrorCode | None = None
    tool_executions: list[ToolExecution] = Field(default_factory=list)
    model_calls: int = 0
    input_tokens: int = 0
    output_tokens: int = 0
    # התאוששות ממזהים לא מורשים: None, "dropped" או "substituted". C# מציג אז Fallback במקום טקסט המודל.
    ids_recovered: str | None = None
    # מדידות זמן (ms) לאבחון: סך זמן המודל, סך זמן הכלים, וטעינת רשימת כלי ה-MCP.
    model_ms: int = 0
    tool_ms: int = 0
    mcp_load_ms: int = 0


class HealthResponse(CamelModel):
    status: Literal["ok"]
    ai_mode: Literal["mock", "vertex"]
    model: str
