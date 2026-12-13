"""Environment-driven configuration for the AI service."""

from __future__ import annotations

import os
from dataclasses import dataclass
from typing import Literal

from dotenv import load_dotenv

AiMode = Literal["mock", "vertex"]

# The only MCP tools the agent may see, even if the server later exposes more.
ALLOWED_MCP_TOOLS: tuple[str, ...] = (
    "search_products",
    "get_product_details",
    "check_availability",
    "find_alternatives",
)


class ConfigurationError(RuntimeError):
    """Raised at startup when the configuration is missing or invalid."""


@dataclass(frozen=True)
class Settings:
    ai_mode: AiMode
    mcp_url: str
    vertex_model: str
    google_cloud_project: str | None
    google_cloud_location: str
    max_input_chars: int = 1000
    max_model_calls: int = 6
    max_tool_calls: int = 8
    request_timeout_seconds: float = 60.0
    mcp_timeout_seconds: float = 10.0
    app_env: str = "development"
    # Incoming: Google ID tokens with this audience, from these service accounts, are required.
    service_auth_enabled: bool = False
    service_auth_audience: str | None = None
    service_auth_allowed_callers: tuple[str, ...] = ()
    # Outgoing: when set, calls to MCP carry an ID token minted for this audience (the C# service URL).
    mcp_auth_audience: str | None = None

    @property
    def is_production(self) -> bool:
        return self.app_env == "production"


def _int_env(name: str, default: int, minimum: int, maximum: int) -> int:
    raw = os.getenv(name)
    if raw is None or raw.strip() == "":
        return default
    try:
        value = int(raw)
    except ValueError as error:
        raise ConfigurationError(f"{name} must be an integer.") from error
    if not minimum <= value <= maximum:
        raise ConfigurationError(f"{name} must be between {minimum} and {maximum}.")
    return value


def _bool_env(name: str) -> bool | None:
    raw = (os.getenv(name) or "").strip().lower()
    if raw == "":
        return None
    if raw in ("true", "1", "yes"):
        return True
    if raw in ("false", "0", "no"):
        return False
    raise ConfigurationError(f"{name} must be true or false.")


def validate_production(settings: Settings) -> list[str]:
    """Problems that must stop a production instance from serving. Values are never included."""
    if not settings.is_production:
        return []
    errors: list[str] = []
    if not settings.service_auth_enabled:
        errors.append("SERVICE_AUTH_ENABLED cannot be false when APP_ENV=production.")
    if not (settings.service_auth_audience or "").startswith("https://"):
        errors.append("SERVICE_AUTH_AUDIENCE must be this service's https URL.")
    if not settings.service_auth_allowed_callers:
        errors.append("SERVICE_AUTH_ALLOWED_CALLERS must list the C# service account email(s).")
    if not settings.mcp_url.startswith("https://"):
        errors.append("MCP_URL must use https in production.")
    if not (settings.mcp_auth_audience or "").startswith("https://"):
        errors.append("MCP_AUTH_AUDIENCE must be the C# service https URL.")
    return errors


def load_settings() -> Settings:
    load_dotenv()

    ai_mode = (os.getenv("AI_MODE") or "").strip().lower()
    if ai_mode not in ("mock", "vertex"):
        # No implicit default: the caller must consciously choose mock or real AI.
        raise ConfigurationError("AI_MODE must be set to 'mock' or 'vertex'.")
    app_env = (os.getenv("APP_ENV") or "development").strip().lower()
    if app_env not in ("development", "production"):
        raise ConfigurationError("APP_ENV must be 'development' or 'production'.")
    service_auth = _bool_env("SERVICE_AUTH_ENABLED")

    settings = Settings(
        ai_mode=ai_mode,  # type: ignore[arg-type]
        mcp_url=os.getenv("MCP_URL", "http://127.0.0.1:5187/mcp"),
        vertex_model=os.getenv("VERTEX_MODEL", "gemini-2.5-flash"),
        google_cloud_project=os.getenv("GOOGLE_CLOUD_PROJECT") or None,
        google_cloud_location=os.getenv("GOOGLE_CLOUD_LOCATION", "us-central1"),
        max_input_chars=_int_env("MAX_INPUT_CHARS", 1000, 1, 10_000),
        max_model_calls=_int_env("MAX_MODEL_CALLS", 6, 1, 20),
        max_tool_calls=_int_env("MAX_TOOL_CALLS", 8, 1, 30),
        request_timeout_seconds=float(_int_env("REQUEST_TIMEOUT_SECONDS", 60, 1, 300)),
        mcp_timeout_seconds=float(_int_env("MCP_TIMEOUT_SECONDS", 10, 1, 120)),
        app_env=app_env,
        service_auth_enabled=service_auth if service_auth is not None else app_env == "production",
        service_auth_audience=os.getenv("SERVICE_AUTH_AUDIENCE") or None,
        service_auth_allowed_callers=tuple(
            caller.strip().lower() for caller in (os.getenv("SERVICE_AUTH_ALLOWED_CALLERS") or "").split(",") if caller.strip()
        ),
        mcp_auth_audience=os.getenv("MCP_AUTH_AUDIENCE") or None,
    )

    if errors := validate_production(settings):
        raise ConfigurationError("Invalid production configuration: " + " ".join(errors))

    if settings.ai_mode == "vertex":
        if not settings.google_cloud_project:
            raise ConfigurationError("GOOGLE_CLOUD_PROJECT is required when AI_MODE=vertex.")
        # google-genai reads these to route Gemini calls through Vertex AI with ADC.
        os.environ["GOOGLE_GENAI_USE_VERTEXAI"] = "TRUE"
        os.environ["GOOGLE_CLOUD_PROJECT"] = settings.google_cloud_project
        os.environ["GOOGLE_CLOUD_LOCATION"] = settings.google_cloud_location

    return settings
