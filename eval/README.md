# Search-quality evaluation

`search-quality.json` holds 16 soft-preference queries over the seeded demo catalog:

- 14 queries have relevant products. A human labelled them by reading each product's description and tags, with
  synonyms counted ("קלילות" counts as lightweight, "ליום ארוך" as long walks). As a result, lexical matching is not
  automatically correct.
- 2 queries ask for attributes that no product has (waterproof shoes, travel bags).

`run_search_eval.py` runs each query once through the real C# `search_products` tool. For every candidate, the
tool returns both a cosine score and a lexical-coverage score. The script then recomputes the hybrid ranking
offline for weights 0.0 to 1.0. Weight 1.0 is the previous cosine-only ranking.

## Results (Vertex `text-multilingual-embedding-002`, 2026-12-13)

| Hybrid semantic weight | P@3 | R@3 | Top-3 items not judged relevant | Grounded false positives |
|---|---|---|---|---|
| 1.0 (baseline, cosine only) | 0.524 | 0.917 | 20 | 0 |
| 0.8 | 0.548 | 0.952 | 19 | 0 |
| **0.1 – 0.7** | **0.595** | **1.000** | **17** | 0 |
| 0.0 (lexical only) | 0.548 | 0.940 | 19 | 0 |

- **The ceiling is 0.595.** Most queries have only one or two relevant products, so even a perfect ranking cannot
  reach a P@3 of 1. The 17 remaining "not relevant" items come from that structure, not from ranking mistakes.
- **The baseline misses three queries:**
  - "נוחות" ranks Morrow Loafer above Harbor Court, which has the tag נוחות.
  - "קלות" leaves Northline Runner, which has the tag קל משקל, out of the top 3.
  - "להליכה ממושכת" misses Pebble Sandal.
- **The hybrid ranks all three correctly.** Neither signal alone is best:
  - Pure lexical drops synonyms, such as Luma Ballet's "קלילות".
  - Pure cosine mostly reflects the topic ("shoes") rather than the attribute.
- **The default weight is 0.4**, the middle of the 0.1 – 0.7 plateau. With 16 queries, picking the single best
  point would overfit.
- **No absolute cosine threshold is used.** Cosine scores for a missing attribute ("עמידות למים", top 0.67) fall in
  the same range as real matches. A missing attribute is instead handled by evidence validation, which marks the
  recommendation as unverified.

## Reproduce

```powershell
# Development backend with Vertex embeddings indexed (this re-embeds 40 products; negligible cost)
$env:Embeddings__Mode="vertex"; $env:Embeddings__Project="<project>"; $env:PORT="5191"
dotnet run --project backend/SmartShop.Api --no-launch-profile -- --index-embeddings
dotnet run --project backend/SmartShop.Api --no-launch-profile
ai-service/.venv/Scripts/python eval/run_search_eval.py --base-url http://127.0.0.1:5191
```

**Limitations:**
- 16 queries over a 40-product demo catalog.
- The labels come from a single annotator.
- The results show that the change is directionally better. They do not prove the system is production-grade.
