# Phase 7A — Production readiness, containers and service security

Status: prepared and verified **locally**. Nothing was deployed, no cloud resource or IAM binding was created,
and **no real Google-issued ID token has been verified yet** (that requires Cloud Run, Phase 7B).

## 1. Files

| Created | Purpose |
|---|---|
| `backend/SmartShop.Api/Security/ServiceAuthentication.cs` | ID token validation (incoming), ID token minting (outgoing), `/mcp` middleware |
| `backend/SmartShop.Api/Hosting/ProductionConfiguration.cs` | `PORT` handling, startup validation, admin command detection |
| `backend/SmartShop.Api/Hosting/CloudLoggingFormatter.cs` | JSON log lines with `severity` for Cloud Logging |
| `backend/Dockerfile`, `.dockerignore` | API + Angular image (context = repo root) |
| `ai-service/app/security.py` | Python ID token verification and minting |
| `ai-service/Dockerfile`, `ai-service/.dockerignore` | AI service image |
| `tests/.../ProductionReadinessTests.cs`, `ai-service/tests/test_service_auth.py` | New tests |

Modified: `Program.cs`, `ai-service/app/config.py`, `main.py`, `agent_service.py`, `ai-service/.env.example`,
`McpProtocolTests.cs` (one test updated deliberately, see §7).

## 2. Architecture and security decisions

```
Browser ──HTTPS──▶ smartshop-api (Cloud Run, allow unauthenticated)
                    ├─ /, /api/*        public (session token for /api/chat)
                    ├─ /health/live|ready
                    └─ /mcp             app-level Google ID token check (aud = API URL, caller = AI SA)
smartshop-api ──ID token (aud = AI URL)──▶ smartshop-ai (Cloud Run, IAM: API SA is the only invoker)
smartshop-ai  ──ID token (aud = API URL)──▶ smartshop-api /mcp
```

* **Why app-level protection for MCP:** the API service must accept anonymous browser traffic, so Cloud Run
  IAM (which is per service, not per path) cannot protect `/mcp`. The middleware reads only the standard
  `Authorization` header; identity headers a client can set (`X-Goog-Authenticated-User-Email`,
  `X-Serverless-Authorization`, …) are ignored.
* **Defense in depth for Python:** platform IAM on the private service *and* in-app verification, so a
  misconfigured IAM policy alone does not open the agent.
* **RunId is not authentication.** It only binds tool calls to a conversation turn.
* **Fail closed:** any validation exception (malformed JWT, key fetch failure) → 401; a missing outgoing
  token means the request is not sent (503 to the user).
* **Production cannot start insecurely:** `ServiceAuth:Enabled=false` / `SERVICE_AUTH_ENABLED=false` is
  rejected outside Development; missing audiences/callers stop startup.
* Development keeps the old loopback workflow (no tokens, dev helper endpoint, MCP open on 127.0.0.1).

**Documentation limitation:** fetching cloud.google.com was not permitted in this environment. Token checks are
delegated to Google's official libraries (`Google.Apis.Auth.GoogleJsonWebSignature`,
`google.oauth2.id_token`), which verify signature, issuer, audience and expiry. Two Cloud Run behaviours are
assumptions to verify in 7B: (a) `Authorization` reaches the container unchanged on the public service;
(b) on the IAM-protected AI service, Cloud Run consumes `X-Serverless-Authorization` and still forwards
`Authorization` intact. The API sends the same token in both headers to cover either behaviour.

## 3. Authentication request flow

1. Browser → `POST /api/chat` (`X-Session-Token`). No Google identity involved.
2. `HttpAiClient` → `ServiceIdentityHandler` asks ADC for an ID token with audience `Ai:Audience`
   (metadata server on Cloud Run, cached and refreshed by `OidcToken`).
3. Request to the AI service carries `Authorization: Bearer <jwt>` and `X-Serverless-Authorization`.
4. Cloud Run IAM checks the caller has `roles/run.invoker`; FastAPI's `require_service_identity` verifies the
   JWT (Google keys, `iss`, `aud = SERVICE_AUTH_AUDIENCE`, `exp`), then `email_verified` and
   `email ∈ SERVICE_AUTH_ALLOWED_CALLERS`. Otherwise 401/403 before the body is processed.
5. The agent mints its own ID token (audience `MCP_AUTH_AUDIENCE`, cached 45 min) and calls `/mcp` with it
   plus `X-SmartShop-Run-Id`.
6. `McpServiceAuthMiddleware` verifies it (audience `ServiceAuth:Audience`, caller in `ServiceAuth:AllowedCallers`).
7. The MCP tool validates the RunId (active, unexpired, bound to the session) as before.

## 4. Dockerfiles

**`backend/Dockerfile`** (3 stages): `node:24-alpine` runs `npm ci` + `ng build`; `dotnet/sdk:10.0`
(10.0.405, matches `global.json`) restores then publishes; `dotnet/aspnet:10.0` runtime gets the published app
plus Angular files in `wwwroot`, runs as the built-in non-root `app` user (UID 1654), `ASPNETCORE_ENVIRONMENT=Production`,
`PORT=8080`. Size 368 MB.

**`ai-service/Dockerfile`**: `python:3.12-slim`, pinned `requirements.txt`, system user UID 10001,
`exec uvicorn … --host 0.0.0.0 --port ${PORT}` (exec → uvicorn is PID 1 and receives SIGTERM). Size 335 MB.
Locally NetFree inspects TLS, so pip needs NetFree's **public** root CA. It is passed as an optional BuildKit
secret, used only inside that `RUN`, never stored in a layer (verified: 0 NetFree certs in the final image).
TLS verification is never disabled. Cloud Build does not need the secret.

Both `.dockerignore` files are allowlists (`*` then explicit includes); `.env`, keys, credentials, `bin/obj`,
`node_modules`, `dist`, test results and the venv never enter the build context.

## 5. Environment variables (names only)

**API (ASP.NET Core, `__` = section separator)**

| Variable | Notes |
|---|---|
| `PORT` | Set by Cloud Run; binds `0.0.0.0:$PORT` |
| `SMARTSHOP_CONNECTION_STRING` / `ConnectionStrings__SmartShop` | From Secret Manager. Cloud SQL socket: `Host=/cloudsql/<project>:<region>:<instance>;…;Maximum Pool Size=10` |
| `Mcp__Enabled` | `true` in production (off by default outside Development) |
| `ServiceAuth__Audience` | API service URL |
| `ServiceAuth__AllowedCallers__0` | AI service account email |
| `Ai__BaseUrl`, `Ai__Audience` | AI service URL (both) |
| `Ai__TimeoutSeconds` | default 90 |
| `Embeddings__Mode` | `vertex` \| `mock` \| `disabled` — required explicitly |
| `Embeddings__Project`, `Embeddings__Location`, `Embeddings__VertexModel` | vertex mode |

**AI service**

| Variable | Notes |
|---|---|
| `APP_ENV` | `production` in the image |
| `AI_MODE` | `vertex` \| `mock` — required, independent of embeddings mode |
| `GOOGLE_CLOUD_PROJECT`, `GOOGLE_CLOUD_LOCATION`, `VERTEX_MODEL` | vertex mode |
| `SERVICE_AUTH_AUDIENCE`, `SERVICE_AUTH_ALLOWED_CALLERS` | incoming verification |
| `MCP_URL`, `MCP_AUTH_AUDIENCE` | outgoing calls to `/mcp` (https required) |
| `REQUEST_TIMEOUT_SECONDS`, `MCP_TIMEOUT_SECONDS`, `MAX_*` | guardrails |

## 6. Database operations

Admin commands run with the same image (Cloud Run Jobs in 7B), never on service startup:
`--migrate` (schema only — new), `--seed` (migrate + demo catalog), `--index-embeddings`.
Serving-configuration validation is skipped for these commands. For a real store, demo seeding would not run in
production at all. Connection pooling: Npgsql pools per instance (default max 100); set
`Maximum Pool Size` so `max instances × pool size` stays below the Cloud SQL connection limit.

## 7. Reliability review

* No transaction is held during remote calls (Phase 4 design unchanged; commit uses optimistic concurrency).
* Timeouts nest: MCP tool call 10 s < agent run 60 s < `HttpAiClient` 90 s < Cloud Run request timeout
  (set ≥ 120 s for the API in 7B). The controller's `CancellationToken` flows into the AI call.
* **Circular starvation risk:** each chat request on the API waits for the AI service, which calls back into the
  API's `/mcp` several times. If all API instances are saturated (max instances × concurrency), callbacks queue
  behind the requests that wait for them until timeouts fire. Mitigation for 7B: keep concurrency high
  (default 80) and max instances > 1 for the API; cap AI service instances so it cannot out-scale the API.
* No retries for chat (non-idempotent): no resilience handler on `HttpAiClient`, frontend never resends.
* Liveness (`/health/live`) has no dependencies; readiness (`/health/ready`, also `/health`) checks PostgreSQL.
  The AI service exposes liveness only, so an API outage cannot cascade into AI restarts.

## 8. Verification (actual results)

| Check | Result |
|---|---|
| .NET tests | **99/99** (70 previous + 29 new) |
| Python tests | **61/61** (40 previous + 21 new), run against the Docker images |
| Angular tests / build | **43/43**, build 198.7 kB |
| MCP smoke test | passed against the API container |
| Image builds | `smartshop-api:local` 368 MB, `smartshop-ai:local` 335 MB, non-root users verified |

Production-mode containers (local Postgres on the compose network): `/health/live` 200, `/health/ready` 200,
`/` Angular RTL 200, `/api/catalog/colors` 200, `POST /api/sessions` 201, `/mcp` without token 401,
malformed token 401 (real validators), spoofed identity headers 401, `/internal/dev/agent-runs` 404,
`/openapi/v1.json` 404, AI `/agent/chat` without/with bad token 401, chat through the API → 503
`ai_unavailable` (no identity available locally → no unauthenticated call). Container logs: JSON with
`severity`, 0 occurrences of the DB password or bearer tokens.

**Bug found by container testing:** Google's .NET library throws `Newtonsoft.Json.JsonReaderException` (not
`InvalidJwtException`) for malformed tokens → 500. Fixed to fail closed, covered by a test using the real validator.

`McpEndpointIsNotMappedOutsideDevelopment` was updated deliberately: Production now refuses to start without
service-auth settings, so the test supplies a valid production configuration and asserts MCP stays unmapped
unless `Mcp:Enabled=true`.

## 9. Remaining risks

* Real Google ID token acceptance, Cloud Run header handling (§2) and metadata-server token minting are unverified.
* Gemini via Vertex AI is still unverified (NetFree locally); first real test will be on Cloud Run.
* Session tokens in `sessionStorage` are exposed to any XSS; CSP headers are not yet set.
* No rate limiting on public `/api/chat` (cost exposure once Gemini is live).
* Expired sessions are not purged (needs a scheduled job).
* `/health` on the AI service reveals the AI mode and model name.

## 10. Phase 7B prerequisites

**APIs:** Cloud Run, Artifact Registry, Cloud Build, Cloud SQL Admin, Secret Manager, Vertex AI (enabled),
IAM Credentials, Cloud Logging.

**Service accounts and minimum roles**

| Identity | Roles |
|---|---|
| `smartshop-api` SA | `roles/cloudsql.client`, `roles/secretmanager.secretAccessor` (DB secret only), `roles/aiplatform.user` (embeddings), `roles/run.invoker` **on the AI service only**, `roles/logging.logWriter` |
| `smartshop-ai` SA | `roles/aiplatform.user` (Gemini), `roles/logging.logWriter`. No DB, no secrets. |
| Deployer (you) | `roles/run.admin`, `roles/iam.serviceAccountUser` on both SAs, `roles/artifactregistry.writer`, `roles/cloudbuild.builds.editor`, `roles/cloudsql.admin`, `roles/secretmanager.admin` |

`allUsers` invoker on the API service only. The AI service stays authenticated-only.

## 11. Cost categories

Cloud SQL instance (largest fixed cost — runs 24/7 unless stopped), Cloud Run CPU/memory per request
(min instances 0 keeps idle cost near zero), Artifact Registry storage, Cloud Build minutes, Vertex AI tokens
(Gemini) and embedding calls, Secret Manager access operations, Cloud Logging beyond the free allotment,
network egress.
