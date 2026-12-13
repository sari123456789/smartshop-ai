# Phase 5 — Semantic retrieval (agentic RAG)

## Pipeline (inside `search_products`, C#)

1. Apply every hard filter in PostgreSQL (category, color, size, audience, price, active, stock > 0).
2. Candidates = eligible products with only their matching variants (bounded at 100; the catalog has 40).
3. If there are no soft preferences: the unchanged deterministic search (ranking `none`).
4. Otherwise embed the approved preferences as a query (`RETRIEVAL_QUERY`) and rank candidates by
   cosine similarity to stored product vectors; ties broken by product ID.
5. Flatten to matching variants and apply the final Top K (≤ 10).
6. Return catalog facts plus description and tags to the agent (the retrieved context), with a receipt.

Ranking can only reorder candidates that already passed all hard filters; it never adds products.
`semanticScore` is a relative ordering signal, not a probability and not evidence of an attribute.

## Ranking statuses

| Status | Meaning |
|---|---|
| `none` | No preferences; deterministic search |
| `semantic` | All candidates ranked |
| `semantic_partial_missing_embeddings` | Some candidates lack a current vector; listed after ranked ones, unscored |
| `unranked_missing_embeddings` | No current vectors; nothing is ranked, query is not embedded |
| `no_candidates` | No product passes the hard filters |
| tool status `embedding_unavailable` | The provider failed; no results, no receipt, no fallback |

A vector is "current" only if its `ModelId` and `Dimensions` match the active provider.

## Storage choice

The official `postgres:17` image used locally does not ship the `vector` extension
(`pg_available_extensions` has no `vector` row). Switching images was out of scope, so vectors are stored as
`real[]` and compared in memory. With 40 products this is trivial. Cloud SQL supports pgvector, so a later
migration can change the column to `vector(768)` and move ranking into SQL (`<=>`).

## Providers (`Embeddings:Mode`, no implicit default)

| Mode | Provider | Notes |
|---|---|---|
| `mock` | `MockEmbeddingProvider` (`mock-lexical-hash-v1`, 256 dims) | Hashed words and trigrams. Lexical overlap only, not a semantic model. Development/tests. |
| `vertex` | `VertexEmbeddingProvider` (`text-multilingual-embedding-002`, 768 dims) | ADC, `:predict`, `RETRIEVAL_DOCUMENT` / `RETRIEVAL_QUERY`. Verified working locally. |
| unset | `DisabledEmbeddingProvider` | Preference searches report `embedding_unavailable`. |

## Indexing

```
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --index-embeddings
```

Content = name, category, description, tags (no price or stock). `ContentHash` = SHA-256 of that text.
A product is re-embedded only if the hash, model ID or dimensions changed. Not exposed over HTTP.
Switching `Embeddings:Mode` requires re-running the indexer (one vector per product).
