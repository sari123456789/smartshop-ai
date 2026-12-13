# Phase 6 — Angular frontend

Angular 21.2 (standalone components, zoneless change detection, signals, strict TypeScript), Hebrew RTL.
The browser talks **only** to the C# API (`/api/...`), never to Python, MCP, PostgreSQL, Gemini or Vertex AI.

## Structure (`frontend/src/app`)

| Path | Role |
|---|---|
| `models/api.models.ts` | Typed mirror of `ChatDtos.cs` / `AgentState.cs` contracts |
| `models/chat.models.ts` | UI view models (`ChatEntry`, `Chip`, `SessionCredentials`) |
| `services/chat-api.service.ts` | `HttpClient` calls, relative URLs, explicit `X-Session-Token` per call |
| `services/session-storage.service.ts` | Session ID + owner token in `sessionStorage` (tab-scoped) |
| `services/error-messages.ts` | Maps C# `error.code` / HTTP status to fixed Hebrew messages |
| `state/chat.store.ts` | Signals-based store: entries, filters, preferences, loading, aiMode, draft |
| `components/*` | Presentational: `product-card`, `filter-chips`, `message-list`, `chat-input` |
| `app.ts` | Shell: header, mock badge, new conversation, composition |

## Behaviour

- Session is created lazily on the first message; credentials are restored on reload via `GET /api/sessions/{id}`
  (message text, filters and preferences only — cards from earlier turns are not stored server-side).
- Product details / availability buttons send `"פרטים על מוצר N"` / `"האם מוצר N במלאי?"`: the existing
  position-based contract. Only the newest result list is actionable, because positions refer to it.
- All text is rendered by interpolation (escaped). No `innerHTML`.
- Embedding failures arrive from the backend as a clarification response and are shown as such.

## Error handling

| Case | UI behaviour |
|---|---|
| 409 `session_conflict` | Error entry, draft restored, read-only `GET` refresh of filters. No automatic resend. |
| 404 `session_not_found` | Local credentials dropped; next message creates a new session. |
| Network error (status 0), 504 `timeout` | Error entry, draft restored, read-only refresh. No retry (outcome may be ambiguous). |
| 503 `ai_unavailable` / `model_unavailable` / `catalog_unavailable` | Specific Hebrew message. |
| 502 `validation_failed` / `limit_exceeded` | "Could not verify against catalog" message. |
| 400 (ProblemDetails or `invalid_message`) | Invalid input message. |

## Development and production

- Dev: `npm start` (port 4200) with `proxy.conf.json` forwarding `/api` to `http://127.0.0.1:5187`.
- Prod: `ng build` → `frontend/dist/smartshop-frontend/browser`. ASP.NET Core serves it with
  `UseDefaultFiles` + `UseStaticFiles` from its web root (same origin, no CORS). No SPA fallback is
  needed because the app has no client-side routes. In Phase 7 the Docker image will copy the build into `wwwroot`.
  Local check: `ASPNETCORE_WEBROOT=<path to browser folder>`.

## Known limitations

- Gemini is still blocked by NetFree; all chat responses come from the deterministic mock LLM (badge shown).
- No end-to-end browser automation (Playwright/Cypress); UI tested with Vitest + TestBed, flows verified over HTTP.
- Restored sessions show text only, not earlier product cards.
- "New conversation" abandons the old server session (it expires after 24h) instead of deleting it.
