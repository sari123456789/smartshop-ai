"""Exercise the local session-aware SmartShop MCP server without calling an LLM.

Phase 4: every tool call is bound to a server-issued AgentRun. The script obtains one deliberately from
the Development-only /internal/dev/agent-runs endpoint and sends it as the X-SmartShop-Run-Id header.
"""

from __future__ import annotations

import asyncio
import sys

import httpx2
from mcp import Client
from mcp.shared.exceptions import MCPError
from mcp_types import CallToolResult
from mcp.client.streamable_http import streamable_http_client


BACKEND_URL = "http://127.0.0.1:5187"
DEFAULT_MCP_URL = f"{BACKEND_URL}/mcp"
RUN_ID_HEADER = "X-SmartShop-Run-Id"
REQUEST_TIMEOUT_SECONDS = 30.0
SEARCH_MESSAGE = "אני מחפשת נעליים לבנות במידה 38 עד 300 שקל"


def get_structured_content(result: CallToolResult) -> dict:
    if result.is_error:
        raise RuntimeError("The MCP tool returned isError=true.")
    if not isinstance(result.structured_content, dict):
        raise RuntimeError("The MCP tool returned no structured object.")
    return result.structured_content


async def create_run(http_client: httpx2.AsyncClient, message: str, previous_results: list[dict] | None = None) -> str:
    response = await http_client.post(
        f"{BACKEND_URL}/internal/dev/agent-runs",
        json={"message": message, "previousResults": previous_results or []},
    )
    response.raise_for_status()
    return response.json()["runId"]


async def call(run_id: str | None, tool: str, arguments: dict) -> CallToolResult:
    headers = {RUN_ID_HEADER: run_id} if run_id else {}
    timeout = httpx2.Timeout(REQUEST_TIMEOUT_SECONDS, read=REQUEST_TIMEOUT_SECONDS)
    try:
        async with httpx2.AsyncClient(timeout=timeout, headers=headers) as http_client:
            transport = streamable_http_client(DEFAULT_MCP_URL, http_client=http_client)
            async with Client(transport, read_timeout_seconds=REQUEST_TIMEOUT_SECONDS) as client:
                return await client.call_tool(tool, arguments, read_timeout_seconds=REQUEST_TIMEOUT_SECONDS)
    except ExceptionGroup as group:
        # The client's task group wraps protocol errors raised while the context closes.
        matched, rest = group.split(MCPError)
        if matched is not None and rest is None:
            leaves = list(_leaves(matched))
            if len(leaves) == 1:
                raise leaves[0] from None
        raise


def _leaves(group: BaseExceptionGroup):
    for error in group.exceptions:
        if isinstance(error, BaseExceptionGroup):
            yield from _leaves(error)
        else:
            yield error


async def run_smoke_test() -> None:
    async with httpx2.AsyncClient(timeout=REQUEST_TIMEOUT_SECONDS) as http_client:
        async with Client(streamable_http_client(DEFAULT_MCP_URL, http_client=http_client)) as client:
            tools = {tool.name for tool in (await client.list_tools()).tools}
        print(f"Discovered MCP tools: {', '.join(sorted(tools))}")
        missing = {"search_products", "get_product_details", "check_availability", "find_alternatives"} - tools
        if missing:
            raise RuntimeError(f"Missing expected MCP tools: {', '.join(sorted(missing))}")

        unauthorized = await call(None, "search_products", {})
        if not unauthorized.is_error:
            raise RuntimeError("A tool call without a RunId was unexpectedly accepted.")
        print("Call without RunId: correctly rejected.")

        run_id = await create_run(http_client, SEARCH_MESSAGE)
        changes = [
            {"field": "category", "op": "set", "value": "shoes", "evidence": "נעליים"},
            {"field": "color", "op": "set", "value": "white", "evidence": "לבנות"},
            {"field": "size", "op": "set", "value": "38", "evidence": "מידה 38"},
            {"field": "maxPrice", "op": "set", "value": "300", "evidence": "עד 300"},
        ]
        search = get_structured_content(await call(run_id, "search_products", {"changes": changes, "limit": 5}))
        results = search.get("results") or []
        if search.get("status") != "ok" or not results:
            raise RuntimeError("The filtered search returned no results.")
        print(f"Search returned {len(results)} products with filterVersion {search['filterVersion']}.")

        invented = get_structured_content(await call(run_id, "search_products", {
            "changes": [{"field": "maxPrice", "op": "clear", "evidence": "בלי תקציב"}]}))
        if invented.get("status") != "rejected":
            raise RuntimeError("A change without evidence in the user message was accepted.")
        print("Change without evidence: correctly rejected.")

        previous = [{"position": 1, "variantId": results[0]["variants"][0]["variantId"], "productId": results[0]["productId"], "kind": "exact"}]
        followup_run = await create_run(http_client, "פרטים על מוצר 1", previous)
        details = get_structured_content(await call(followup_run, "get_product_details", {"position": 1}))
        availability = get_structured_content(await call(followup_run, "check_availability", {"position": 1}))
        print(f"get_product_details(position=1) status: {details.get('status')}")
        print(f"check_availability(position=1) status: {availability.get('status')}")

        try:
            invalid = await call(run_id, "search_products", {"limit": 101})
            if not invalid.is_error:
                raise RuntimeError("Invalid limit was unexpectedly accepted.")
            print("Invalid input: correctly reported as a tool error.")
        except MCPError:
            print("Invalid input: correctly rejected as an MCP protocol error.")

        budget_run = await create_run(http_client, "נעליים לנשים עד 249")
        await call(budget_run, "search_products", {"changes": [
            {"field": "category", "op": "set", "value": "shoes", "evidence": "נעליים"},
            {"field": "targetAudience", "op": "set", "value": "women", "evidence": "לנשים"},
            {"field": "maxPrice", "op": "set", "value": "249", "evidence": "עד 249"},
        ]})
        alternatives = get_structured_content(await call(budget_run, "find_alternatives", {"relaxationType": "price"}))
        print(f"find_alternatives returned {len(alternatives.get('alternatives', []))} alternatives.")
        print("MCP smoke test completed successfully.")


async def main() -> int:
    try:
        await asyncio.wait_for(run_smoke_test(), timeout=90.0)
        return 0
    except ExceptionGroup as error:
        nested_types = sorted({type(exception).__name__ for exception in error.exceptions})
        print(f"MCP grouped failure: {', '.join(nested_types)}", file=sys.stderr)
    except MCPError as error:
        print(f"MCP protocol/connection failure: {type(error).__name__}", file=sys.stderr)
    except (httpx2.HTTPError, OSError, TimeoutError) as error:
        print(f"MCP connection failure: {type(error).__name__}", file=sys.stderr)
    except RuntimeError as error:
        print(f"MCP smoke test failed: {error}", file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
