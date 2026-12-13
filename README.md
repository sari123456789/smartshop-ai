# SmartShop AI

A Hebrew conversational shopping assistant for a clothing and footwear store. Shoppers describe what they want in
free text (“white shoes, size 38, up to 300 ₪”). The assistant asks a clarifying question when the request is
ambiguous, remembers the filters you already gave, and returns only products that really exist in the catalog.

**Live application:** https://smartshop-api-683791133859.me-west1.run.app

## The problem

Keyword search breaks on natural Hebrew. A plain LLM chatbot breaks in a different way: it can invent products,
prices or stock. SmartShop AI lets the model understand the request. Every fact (products, variants, prices,
stock) comes from the database through audited tool calls, and the backend validates every product the model
mentions before the user sees it.

## Architecture

```mermaid
flowchart LR
    U[Browser<br/>Angular RTL app] -->|HTTPS /api| API
    subgraph CR1[Cloud Run: smartshop-api — public]
        API[ASP.NET Core API<br/>+ static Angular build]
        MCP[/MCP server /mcp/]
    end
    subgraph CR2[Cloud Run: smartshop-ai — private]
        AG[FastAPI + Google ADK<br/>one LlmAgent]
    end
    API -->|POST /agent/chat<br/>Google ID token| AG
    AG -->|Gemini via Vertex AI| G[(Vertex AI<br/>Gemini)]
    AG -->|MCP tools + RunId<br/>Google ID token| MCP
    MCP --> API
    API -->|query embeddings| E[(Vertex AI<br/>text-multilingual-embedding-002)]
    API --> DB[(Cloud SQL<br/>PostgreSQL)]
```

| Component | Technology | Responsibility |
|---|---|---|
| Frontend | Angular 21 (standalone, zoneless, signals), RTL | Chat UI, product cards, session token in `sessionStorage` |
| Backend | ASP.NET Core (.NET 10), EF Core, Npgsql | **Source of truth**: catalog, sessions, filter state, MCP tools, response validation, rate limiting |
| AI service | Python 3.12, FastAPI, Google ADK 2.16, google-genai | One agent that plans tool calls and writes the Hebrew answer |
| Model | Gemini (`gemini-3.5-flash-lite`) on Vertex AI | Language understanding only — never a source of product facts |
| Semantic search | Vertex AI `text-multilingual-embedding-002` (768 dims) | Re-ranks catalog matches by meaning |
| Database | PostgreSQL (Cloud SQL in production, Docker locally) | Catalog, sessions, messages, agent runs, embeddings |

## How a chat turn works

1. The browser sends `POST /api/chat` with the session token. C# loads the session (current filters, last
   results, history) and creates a short-lived **AgentRun** (RunId, 3-minute lifetime).
2. C# calls the private AI service with a Google-signed ID token.
3. The ADK agent calls MCP tools on the C# server (`search_products`, `get_product_details`, …). Each MCP
   request carries the RunId and the AI service's own ID token. C# runs the query and records a **receipt** for
   every product it returned.
4. Filter changes are sent as a **Filter Patch** (`set` / `clear` / `keep` / `reset`). Each change must quote
   evidence from the current user message, so the model cannot silently drop or invent constraints.
5. The agent finishes with `submit_final_answer`. C# accepts only products that appear in the run's receipts,
   commits the new session state with optimistic concurrency (`Version`), and returns product cards.

There is no silent fallback: if Gemini or MCP fails, the user gets a clear error, never a mock answer.

## Data model

| Table | Purpose |
|---|---|
| `Categories`, `Colors`, `Sizes` | Lookup tables (unique slugs / size triples) |
| `Products` | 40 demo products (Hebrew descriptions, tags, target audience) |
| `ProductVariants` | Color × size × price × stock, unique `SKU` |
| `ProductEmbeddings` | One `real[]` vector per product + model ID + content hash |
| `Sessions` | Hashed owner token, filters, preferences, last results, `Version` |
| `Messages` | Conversation history |
| `AgentRuns` | Per-turn authorization, working state, tool receipts, `Revision` |

## Search quality and grounded recommendations

**Hard filters vs soft preferences.**
- Hard filters (category, color, size, price, audience, stock) are applied in PostgreSQL and are guaranteed.
- Soft preferences ("נוחות", "אלגנטי") only rank the products that already passed every hard filter.

**Product-level retrieval.** `search_products` returns distinct products, 5 by default from up to 100 candidates.
Each product comes with all of its variants that pass the filters, plus its description and tags. A product with
many variants therefore cannot crowd out other products.

**Hybrid ranking.** The score is `0.4 × normalized cosine + 0.6 × lexical coverage` of the preference terms:
- Lexical coverage uses light Hebrew prefix/suffix matching, with IDF over the candidate set.
- Words under negation ("לא נוחות") do not count.
- The weight was calibrated on a labelled set, not chosen by hand.

| Ranking (16 queries, real Vertex embeddings) | P@3 | R@3 |
|---|---|---|
| Cosine only (previous) | 0.524 | 0.917 |
| Hybrid, any weight 0.1–0.7 | **0.595** (the maximum achievable on this set) | **1.000** |
| Lexical only | 0.548 | 0.940 |

Details and a reproduction script are in [eval/README.md](eval/README.md). No absolute cosine threshold is used:
a query for an attribute the catalog does not have scored in the same range as real matches.

**Grounded recommendations.** For every product it recommends, the agent must quote text from that product's own
catalog data. C# accepts a product as matching the preference only if the quote meets all three conditions:
1. It appears, not under negation, in **that** product's description or tags.
2. It covers **every** content term of the preference.
3. It is not itself negated. "לא מתאים להליכה ממושכת" is rejected.

Products that pass every hard filter but have no such evidence are shown as **alternatives**, labelled "meets the
filters, no evidence for the preference". If no product has evidence, the reply says so explicitly. The message
never claims "matches all requirements".

**Conversation context.** Within one category, a message refines the search: unchanged fields stay. Changing the
category starts a new search:
- Only fields the user explicitly keeps ("באותו צבע") carry over, and the keep needs evidence from the message.
- A size or audience that no active product of the new category uses is dropped and reported to the agent
  (`droppedFilters`).
- "Show more" skips the products already shown.
- A reset still requires an explicit request.

**Category integrity, enforced in C#.**
- C# does not rely on the model to change the category. If the current message names exactly one catalog
  category (matched against the Hebrew names in the `Categories` table, with singular/plural forms, ignoring
  negated mentions), and the resulting filters search a different category, the change is rejected.
  The agent must then set the category or ask.
- Every card, recommendation or alternative, is re-checked against the active hard filters before it is shown.
- A rejected search changes nothing: it leaves no new filters, no new filter version and no receipt. The agent
  gets an explicit error ("Set category to 'shoes'") and can retry. `find_alternatives` applies the same guard, so
  alternatives cannot come from the stale category either.
- If the model keeps repeating the mistake, the run stops at the existing call limits (`MAX_TOOL_CALLS` /
  `MAX_MODEL_CALLS`). The user then gets an error response with no products.

All conversation state is owned by C#. No extra LLM call is needed for any of this.

Embeddings are stored as `real[]` and compared by cosine similarity in memory over the already-filtered
candidates. The catalog is small, so pgvector was deliberately not added. Re-indexing is incremental:
a product is embedded again only when its content hash, model or dimensions change.

## Security decisions

- **Service-to-service authentication** uses Google OIDC ID tokens. The tokens come from the Cloud Run metadata
  server, so no key files are needed. The audience is checked on both sides, and so is an allowlist of caller
  service accounts.
- **The AI service is private.** It is protected twice: by Cloud Run IAM (`run.invoker`) and by token
  verification inside the app.
- **`/mcp` lives on the public service.** It is protected at the application level, and only the standard
  `Authorization` header is read. Client-supplied identity headers are ignored.
- **The RunId is not authentication.** It only binds tool calls to one chat turn.
- **Fail closed.** Invalid configuration stops startup in production. Any token-validation error returns 401.
  Development-only endpoints are not mapped in production.
- **Rate limiting** applies to `POST /api/chat` (10/min per client) and to the session endpoints (20/min per
  client). Over the limit, the API returns HTTP 429 with `Retry-After`. MCP, health checks and static files have
  no limit.
- **The database runtime user (`smartshop_runtime`) has the minimum grants.** Catalog and embeddings tables are
  read-only, and there is no DDL. Migrations, seeding and indexing run as separate Cloud Run Jobs with the admin
  user.
- **Logs** are structured JSON for Cloud Logging. They never contain tokens, connection strings or prompts.
  Model failures log only the HTTP status, the error status/reason codes, the model, the location and the
  request ID.

## Run locally (mock AI — no cloud access needed)

Prerequisites: Docker, .NET 10 SDK, Node 24, Python 3.12.

```powershell
# 1. Database
Copy-Item .env.example .env          # then set your own local password
docker compose up -d --wait

# 2. Backend (http://127.0.0.1:5187). Set SMARTSHOP_CONNECTION_STRING to your local database first.
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --seed              # schema + demo catalog
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --index-embeddings  # mock embeddings
dotnet run --project backend/SmartShop.Api --no-launch-profile

# 3. AI service in deterministic mock mode (http://127.0.0.1:8081)
cd ai-service
python -m venv .venv
.\.venv\Scripts\python -m pip install -r requirements-dev.txt
$env:AI_MODE = "mock"; .\.venv\Scripts\python -m uvicorn app.main:app --host 127.0.0.1 --port 8081

# 4. Frontend (http://localhost:4200, proxies /api to the backend)
cd frontend; npm ci; npm start
```

Mock mode (`AI_MODE=mock`, `Embeddings__Mode=mock`) uses a deterministic model and lexical-hash embeddings. Its
answers are clearly labelled as mock. To use real Gemini locally, set `AI_MODE=vertex` and
`GOOGLE_CLOUD_PROJECT`, and sign in with `gcloud auth application-default login`.

## Tests

| Suite | Command | Result (latest local run) |
|---|---|---|
| .NET integration (Testcontainers PostgreSQL) | `dotnet test tests/SmartShop.Api.IntegrationTests` | 172 passed |
| Python (unit + integration against the local API) | `cd ai-service; .\.venv\Scripts\python -m pytest -q` | 72 passed |
| Angular (Vitest) | `cd frontend; npx ng test --watch=false` | 45 passed |

## Deploy to Google Cloud

Project `gcp-infra-lab-2026`, region `me-west1`, Artifact Registry repository `smartshop`.

```bash
REG=me-west1-docker.pkg.dev/gcp-infra-lab-2026/smartshop
docker build -f backend/Dockerfile -t $REG/smartshop-api:v3 .
docker build -t $REG/smartshop-ai:v3 ai-service
docker push $REG/smartshop-api:v3 && docker push $REG/smartshop-ai:v3

# The MCP / C#-Python contract changed in v3, so both services switch together:
# 1) create both revisions without traffic, 2) once both are Ready, move traffic on both.
for s in smartshop-ai smartshop-api; do
  gcloud run deploy $s --image $REG/$s:v3 --no-traffic --tag v3 --region me-west1 --project gcp-infra-lab-2026
done
gcloud run services update-traffic smartshop-ai  --to-latest --region me-west1 --project gcp-infra-lab-2026
gcloud run services update-traffic smartshop-api --to-latest --region me-west1 --project gcp-infra-lab-2026

# Coordinated rollback to the previous pair of revisions:
gcloud run services update-traffic smartshop-ai  --to-revisions <previous-ai-revision>=100  --region me-west1 --project gcp-infra-lab-2026
gcloud run services update-traffic smartshop-api --to-revisions <previous-api-revision>=100 --region me-west1 --project gcp-infra-lab-2026
```

Environment variables (names only; values live in Cloud Run and Secret Manager):

- **smartshop-api:**
  - `SMARTSHOP_CONNECTION_STRING`, taken from Secret Manager
  - `Mcp__Enabled`
  - `ServiceAuth__Audience`, `ServiceAuth__AllowedCallers__0`
  - `Ai__BaseUrl`, `Ai__Audience`
  - `Embeddings__Mode`, `Embeddings__Project`
  - optional: `RateLimiting__ChatPermitsPerMinute`, `RateLimiting__SessionPermitsPerMinute`
- **smartshop-ai:**
  - `AI_MODE`
  - `GOOGLE_CLOUD_PROJECT`, `GOOGLE_CLOUD_LOCATION`, `VERTEX_MODEL`
  - `SERVICE_AUTH_AUDIENCE`, `SERVICE_AUTH_ALLOWED_CALLERS`
  - `MCP_URL`, `MCP_AUTH_AUDIENCE`

Admin operations run as Cloud Run Jobs with the same API image: `--migrate`, `--seed`, `--index-embeddings`.

More detail: [docs/phase7a-production-readiness.md](docs/phase7a-production-readiness.md).

## Status

**Verified in production** (from Cloud Logging, 2026-12-13):
- Session creation (201) and the catalog endpoints (200).
- A full chat turn (200). On that turn, the API called the private AI service with an ID token, the agent called
  Gemini on Vertex AI, and MCP `search_products` ran through authenticated `/mcp`.
- Semantic re-ranking with Vertex embeddings.
- PostgreSQL reads and writes from the API service. The configured database user was not inspected.

**Known limitations:**
- One follow-up turn failed with HTTP 403 from Gemini (`model_unavailable`), and the cause is still under
  investigation. Structured error logging was added to capture the reason code.
- Not yet verified in production: multi-turn context carry-over, the “no matching products” flow, live 429
  responses, and live `/mcp` rejection of unauthenticated calls. These are covered by automated tests locally.
- Rate limits are counted in memory per instance. With N instances, one client can get up to N × the limit.
- Expired sessions and messages are not purged yet.
- Synonyms are not accepted as evidence. A product described as "ליום ארוך" is ranked high for "הליכה ממושכת" but
  is shown as an alternative without evidence. This is a deliberately conservative rule.
- Negation handling is a fixed window (3 words after לא/אין/בלי/ללא/אינו...). Long-distance or implicit negation
  is not detected.
- Category detection uses the catalog's Hebrew category names only. A message that names a product type
  without using a category word ("סניקרס", "מגפונים") is not enforced and relies on the model.
- Tool arguments are not logged (they contain user words). Searches log only catalog slugs, field names and
  counts.
- "Show more" skips only the products from the previous answer. A third request may repeat products from the first.
- The evaluation set is small (16 queries, a 40-product catalog, one annotator). It shows a direction, not a
  statistical guarantee.
- The v3 behaviour with Gemini (quote selection, intent handling) is covered locally only with the deterministic
  mock model. It still needs manual checks on the live site.

**Future improvements:**
- A scheduled cleanup job.
- A distributed rate limit (Redis or Cloud Armor).
- pgvector for a larger catalog.
- Streaming responses.
- A CI pipeline with Cloud Build.
