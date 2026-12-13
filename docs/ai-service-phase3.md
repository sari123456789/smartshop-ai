# Phase 3 — Python AI service (FastAPI + Google ADK)

## Flow

```
POST /agent/chat (FastAPI, Pydantic)
  -> AgentService.chat            new RunLedger (ContextVar), McpToolset, Runner, InMemorySession
  -> preflight toolset.get_tools  fail with mcp_unavailable if any allowlisted tool is missing
  -> Runner.run_async             single LlmAgent; model = Gemini (vertex) | DeterministicShoppingLlm (mock)
       model -> function_call -> before_tool (count/limit) -> MCP Streamable HTTP -> C# -> PostgreSQL
                                  after_tool  (record trusted IDs)
       model -> submit_final_answer (local FunctionTool, skip_summarization ends the run)
  -> RunLedger.validate           exact IDs only from search_products, alternatives only from find_alternatives
  -> ChatResponse                 or a controlled error (503/504/502/500)
```

## Modes

| AI_MODE | Model | Notes |
|---|---|---|
| `mock` | `DeterministicShoppingLlm` (a real `BaseLlm`) | Real Runner, MCP, C# and DB. Every message is prefixed with a mock label. |
| `vertex` | `Gemini` via Vertex AI + ADC | Failures return `model_unavailable`. No fallback to mock. |

`AI_MODE` has no default; the service refuses to start without it.

## Guardrails

`MAX_INPUT_CHARS`, `MAX_MODEL_CALLS` (ADK `RunConfig.max_llm_calls`), `MAX_TOOL_CALLS` (before_tool callback),
`REQUEST_TIMEOUT_SECONDS` (`asyncio.timeout`), MCP tool allowlist (`tool_filter`), runner closed in `finally`.

## Run

```powershell
cd ai-service
.\.venv\Scripts\python -m pip install -r requirements-dev.txt
$env:AI_MODE="mock"; .\.venv\Scripts\python -m uvicorn app.main:app --host 127.0.0.1 --port 8081
.\.venv\Scripts\python -m pytest -q
```

Integration tests are skipped automatically when the C# backend is not running on port 5187.
