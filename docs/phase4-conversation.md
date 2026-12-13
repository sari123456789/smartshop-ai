# Phase 4 — Stateful conversation and C# ↔ Python integration

## Request flow

```
POST /api/chat (X-Session-Token)
  C# ChatService: verify owner token hash -> load session (no tracking) -> create AgentRun (copy of filters, previous results)
  C# HttpAiClient -> Python POST /agent/chat {requestId, runId, message, context}   (no DB transaction held)
    ADK Runner -> model -> MCP tools with header X-SmartShop-Run-Id
      C# AgentToolService: validate run -> apply Filter Patch to run working state -> query catalog -> store receipt
    model -> submit_final_answer -> Python RunLedger (defense in depth) -> provisional decision
  C# FinalResponseValidator: receipts + current filter version + DB re-read -> deterministic Hebrew cards
  C# commit: UPDATE Sessions ... WHERE Version = run.SessionVersion  (409 on conflict), messages, run completed
```

## Tables

| Table | Purpose |
|---|---|
| `Sessions` | Owner token hash, approved filters/preferences/last results (jsonb), `Version` concurrency token, sliding 24h expiry |
| `Messages` | User/assistant turns, used as bounded history (last 10, 500 chars each) |
| `AgentRuns` | Per-turn working state + tool receipts (jsonb), status, `Revision` concurrency token, 3 minute lifetime |

## Cleanup requirements

- Expired AgentRuns are deleted opportunistically (older than 1 hour past expiry) whenever a new run is created.
- Expired Sessions are never served (checked on every access) but are not yet deleted. Before production,
  add a scheduled job (e.g. Cloud Scheduler -> internal endpoint) deleting expired sessions; messages and runs cascade.

## Filter Patch

Ops `set`, `clear`, `keep`, `reset`. Unmentioned fields keep their values. Every `set`/`clear`/`reset` needs
evidence that is a verbatim substring of the current message; prices and sizes must also appear in the evidence.
Values are checked against catalog tables, and the result must be consistent (min ≤ max, existing size combination).
`reset` needs an explicit new-search phrase or the trusted `resetSession` flag from the UI.

**Limitation:** evidence matching only blocks obviously unsupported changes. It does not prove that the model
mapped the Hebrew words to the right value (e.g. "לבנות" → `white`); the slug comes from the model.

## Security notes

- A RunId is not service authentication. MCP and `/internal/dev/agent-runs` are mapped only in Development on 127.0.0.1.
- Service-to-service authentication (Cloud Run IAM / OIDC) is required before any deployment (Phase 7).
