using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SmartShop.Api.Agent;

namespace SmartShop.Api.Mcp;

/// <summary>
/// Session-aware agent tools. The AgentRun is identified by a transport header set by the AI service,
/// never by a tool argument, so the model cannot choose or invent it. A RunId is not service
/// authentication: this endpoint is mapped only in Development on loopback.
/// </summary>
[McpServerToolType]
public sealed class SmartShopMcpTools
{
    public const string RunIdHeader = "X-SmartShop-Run-Id";

    [McpServerTool(Name = "search_products", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Applies validated filter changes to the current conversation's working filters, then returns distinct products (each with its variants that match ALL hard filters), ranked by the soft preferences. Fields you do not mention keep their current values, except that changing the category starts a new search: only fields you explicitly 'keep' with evidence carry over, and filters that do not exist for the new category are dropped and listed in droppedFilters.")]
    public static Task<AgentSearchResult> SearchProductsAsync(
        AgentToolService tools,
        IHttpContextAccessor http,
        CancellationToken cancellationToken,
        [Description("Filter changes derived from the CURRENT user message only. Omit or pass [] to search with the current filters unchanged.")] FilterChange[]? changes = null,
        [Description("Maximum number of distinct products to return, 1-10. Defaults to 5.")] int limit = AgentToolService.DefaultProducts,
        [Description("What the user wants: refine (default: update/narrow the current search), new_search (start a new search, even in the same category), browse_all (\"all the <category>\", several categories, or \"the whole catalog\": only the category scope, clears narrowing filters and preferences), clear_preferences (remove all soft preferences, keep hard filters), more (next page of the same search, no changes), reset (clear all filters and preferences). To clear one field use refine with op clear.")] string? intent = null,
        [Description("Required for every intent except refine: an exact quote from the current user message that expresses that intent.")] string? intentEvidence = null) =>
        ExecuteAsync(() => tools.SearchAsync(GetRunId(http), changes, limit, cancellationToken, intent, intentEvidence));

    [McpServerTool(Name = "get_product_details", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns current details of a product the user was shown in the previous answer, addressed by its 1-based position in that list.")]
    public static Task<AgentPositionResult> GetProductDetailsAsync(
        AgentToolService tools,
        IHttpContextAccessor http,
        [Description("1-based position in the previously shown result list.")] int position,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => tools.GetDetailsAsync(GetRunId(http), ValidatePosition(position), cancellationToken));

    [McpServerTool(Name = "check_availability", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns current stock and price of a previously shown product, addressed by its 1-based position. Never reserves stock.")]
    public static Task<AgentAvailabilityResult> CheckAvailabilityAsync(
        AgentToolService tools,
        IHttpContextAccessor http,
        [Description("1-based position in the previously shown result list.")] int position,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => tools.CheckAvailabilityAsync(GetRunId(http), ValidatePosition(position), cancellationToken));

    [McpServerTool(Name = "find_alternatives", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Finds alternatives to the current approved filters by relaxing exactly one constraint: 'price' (at most 10% above maxPrice) or 'color'. Never changes the approved filters.")]
    public static Task<AgentAlternativesResult> FindAlternativesAsync(
        AgentToolService tools,
        IHttpContextAccessor http,
        [Description("Exactly one constraint to relax: 'price' or 'color'.")] string relaxationType,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => tools.FindAlternativesAsync(GetRunId(http), relaxationType, cancellationToken));

    private static Guid GetRunId(IHttpContextAccessor http)
    {
        var header = http.HttpContext?.Request.Headers[RunIdHeader].ToString();
        if (!Guid.TryParse(header, out var runId))
        {
            throw new AgentRunNotAuthorizedException();
        }
        return runId;
    }

    private static int ValidatePosition(int position) =>
        position is >= 1 and <= AgentToolService.MaxResults * 2
            ? position
            : throw new ValidationException("position must be a positive 1-based index of a previously shown result.");

    private static async Task<T> ExecuteAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (ValidationException exception)
        {
            throw new McpProtocolException(exception.Message, McpErrorCode.InvalidParams);
        }
        catch (AgentRunNotAuthorizedException exception)
        {
            throw new McpException(exception.Message);
        }
        catch (DbException)
        {
            throw new McpException("Catalog database is unavailable.");
        }
    }
}
