"""Search-quality evaluation for SmartShop soft preferences.

Runs every labeled query through the REAL C# search_products tool (MCP, Development backend) and records,
for each hard-filtered candidate, the cosine score and the lexical coverage score that C# computed.
The hybrid ranking is then recomputed offline for a sweep of weights, so one tool call per query
evaluates every weight. Weight 1.0 is the old cosine-only ranking (baseline).

Usage (backend in Development with the embeddings to evaluate already indexed):
  ai-service/.venv/Scripts/python eval/run_search_eval.py --base-url http://127.0.0.1:5191
"""

from __future__ import annotations

import argparse
import asyncio
import json
import statistics
import sys
from pathlib import Path

import httpx2
from mcp import Client
from mcp.client.streamable_http import streamable_http_client

K = 3
WEIGHTS = [round(step / 10, 1) for step in range(11)]
RUN_ID_HEADER = "X-SmartShop-Run-Id"


async def search(base_url: str, query: dict) -> list[dict]:
    message = query["preference"]
    async with httpx2.AsyncClient(timeout=60) as http:
        response = await http.post(f"{base_url}/internal/dev/agent-runs", json={"message": message})
        response.raise_for_status()
        run_id = response.json()["runId"]
    changes = [{"field": "category", "op": "set", "value": query["category"], "evidence": message},
               {"field": "preference.feature", "op": "set", "value": query["preference"], "evidence": message}]
    async with httpx2.AsyncClient(timeout=60, headers={RUN_ID_HEADER: run_id}) as http:
        async with Client(streamable_http_client(f"{base_url}/mcp", http_client=http), read_timeout_seconds=60) as client:
            result = await client.call_tool("search_products", {"changes": changes, "limit": 10}, read_timeout_seconds=60)
    payload = result.structured_content
    if payload.get("status") != "ok" or payload.get("ranking") != "semantic":
        raise SystemExit(f"{query['id']}: unexpected status={payload.get('status')} ranking={payload.get('ranking')}")
    if payload.get("hasMore"):
        raise SystemExit(f"{query['id']}: more than 10 candidates; the offline sweep needs the full candidate set")
    return payload["results"]


async def search_with_price(base_url: str, query: dict) -> list[dict]:
    message = f"{query['preference']} עד {query['maxPrice']}"
    async with httpx2.AsyncClient(timeout=60) as http:
        response = await http.post(f"{base_url}/internal/dev/agent-runs", json={"message": message})
        response.raise_for_status()
        run_id = response.json()["runId"]
    changes = [{"field": "category", "op": "set", "value": query["category"], "evidence": query["preference"]},
               {"field": "maxPrice", "op": "set", "value": str(query["maxPrice"]), "evidence": f"עד {query['maxPrice']}"},
               {"field": "preference.feature", "op": "set", "value": query["preference"], "evidence": query["preference"]}]
    async with httpx2.AsyncClient(timeout=60, headers={RUN_ID_HEADER: run_id}) as http:
        async with Client(streamable_http_client(f"{base_url}/mcp", http_client=http), read_timeout_seconds=60) as client:
            result = await client.call_tool("search_products", {"changes": changes, "limit": 10}, read_timeout_seconds=60)
    payload = result.structured_content
    if payload.get("status") != "ok":
        raise SystemExit(f"{query['id']}: unexpected status={payload.get('status')} errors={payload.get('errors')}")
    return payload["results"]


def rank(results: list[dict], weight: float) -> list[dict]:
    cosine = [item["semanticScore"] for item in results]
    low, high = min(cosine), max(cosine)
    def hybrid(item: dict) -> float:
        semantic = (item["semanticScore"] - low) / (high - low) if high > low else 0.0
        return weight * semantic + (1 - weight) * item["lexicalScore"]
    return sorted(results, key=lambda item: (-hybrid(item), item["productId"]))


def metrics(ranked: list[dict], relevant: set[str]) -> dict:
    top = [item["name"] for item in ranked[:K]]
    hits = sum(name in relevant for name in top)
    return {
        "precision": hits / K if relevant else None,
        "recall": hits / min(K, len(relevant)) if relevant else None,
        # Top-K products a human did not judge relevant: recommending them as "matching" would be unsupported.
        "unsupported": K - hits if relevant else min(K, len(ranked)),
        # Products the validator could accept as grounded (every preference term covered by the product text).
        "grounded_false": sum(item["lexicalScore"] >= 0.999 and item["name"] not in relevant for item in ranked[:K]),
        "top": top,
    }


async def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://127.0.0.1:5191")
    parser.add_argument("--dataset", default=str(Path(__file__).with_name("search-quality.json")))
    parser.add_argument("--output", default=str(Path(__file__).with_name("results.json")))
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")

    queries = json.loads(Path(args.dataset).read_text(encoding="utf-8"))["queries"]
    runs = []
    for query in queries:
        results = await (search_with_price if "maxPrice" in query else search)(args.base_url, query)
        runs.append((query, results))

    sweep = []
    for weight in WEIGHTS:
        per_query = {query["id"]: metrics(rank(results, weight), set(query["relevant"])) for query, results in runs}
        labeled = [value for value in per_query.values() if value["precision"] is not None]
        sweep.append({
            "weight": weight,
            "precision_at_k": round(statistics.mean(value["precision"] for value in labeled), 3),
            "recall_at_k": round(statistics.mean(value["recall"] for value in labeled), 3),
            "unsupported_in_top_k": sum(value["unsupported"] for value in labeled),
            "grounded_false_positives": sum(value["grounded_false"] for value in per_query.values()),
            "per_query": per_query,
        })

    print(f"K={K}, queries={len(runs)} ({sum(bool(q['relevant']) for q, _ in runs)} labeled, "
          f"{sum(not q['relevant'] for q, _ in runs)} absent-attribute)")
    print("weight  P@K    R@K    unsupported  grounded-false")
    for row in sweep:
        print(f"{row['weight']:<6}  {row['precision_at_k']:<5}  {row['recall_at_k']:<5}  "
              f"{row['unsupported_in_top_k']:<11}  {row['grounded_false_positives']}")
    Path(args.output).write_text(json.dumps({"k": K, "sweep": sweep, "candidates": {
        query["id"]: [{key: item[key] for key in ("name", "semanticScore", "lexicalScore")} for item in results]
        for query, results in runs}}, ensure_ascii=False, indent=1), encoding="utf-8")


if __name__ == "__main__":
    asyncio.run(main())
