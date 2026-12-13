"""Model (Vertex/Gemini) failures are logged with allowlisted fields only."""

from __future__ import annotations

import json
import logging

from google.genai import errors as genai_errors

from app.agent_service import _error_reason, _model_error, _safe_token
from app.main import CloudLoggingFormatter

SECRET_PROMPT = "user prompt with private text"


def _forbidden() -> genai_errors.ClientError:
    return genai_errors.ClientError(403, {"error": {
        "code": 403,
        "status": "PERMISSION_DENIED",
        "message": f"Permission denied while processing: {SECRET_PROMPT}",
        "details": [
            {"@type": "type.googleapis.com/google.rpc.ErrorInfo", "reason": "IAM_PERMISSION_DENIED",
             "domain": "aiplatform.googleapis.com", "metadata": {"permission": "aiplatform.endpoints.predict"}},
        ],
    }})


def test_reason_is_read_from_error_info() -> None:
    error = _forbidden()
    assert error.code == 403 and _safe_token(error.status) == "PERMISSION_DENIED"
    assert _error_reason(error) == "IAM_PERMISSION_DENIED"


def test_api_error_is_found_inside_wrapped_exceptions() -> None:
    error = _forbidden()
    try:
        try:
            raise error
        except genai_errors.ClientError as inner:
            raise RuntimeError("node failed") from inner
    except RuntimeError as outer:
        assert _model_error(ExceptionGroup("run", [outer])) is error


def test_unsafe_or_missing_values_are_dropped() -> None:
    assert _safe_token("PERMISSION_DENIED") == "PERMISSION_DENIED"
    assert _safe_token(SECRET_PROMPT) is None
    assert _safe_token(None) is None
    assert _error_reason(genai_errors.ClientError(403, {"error": {"message": SECRET_PROMPT}})) is None
    assert _error_reason(genai_errors.ClientError(403, ["not a dict"])) is None


def test_cloud_log_entry_carries_structured_fields_without_message_body() -> None:
    fields = {"requestId": "abc", "httpStatus": 403, "status": "PERMISSION_DENIED",
              "reason": "IAM_PERMISSION_DENIED", "model": "gemini-x", "location": "global"}
    record = logging.LogRecord("smartshop", logging.WARNING, __file__, 1, "Model call failed for %s", ("abc",), None)
    record.model_error = fields
    entry = json.loads(CloudLoggingFormatter().format(record))
    assert entry["severity"] == "WARNING" and entry["modelError"] == fields
    assert SECRET_PROMPT not in json.dumps(entry)
