using System.Text.Json;
using System.Text.Json.Serialization;
using SmartShop.Api.DTOs;

namespace SmartShop.Api.Agent;

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string? json) where T : new() =>
        string.IsNullOrWhiteSpace(json) ? new T() : JsonSerializer.Deserialize<T>(json, Options) ?? new T();
}

/// <summary>Approved hard filters. Every filter applies to the same product variant.</summary>
public sealed record SearchFilters
{
    public string? Category { get; init; }
    public string? Color { get; init; }
    public string? Size { get; init; }
    public string? SizeType { get; init; }
    public string? SizeSystem { get; init; }
    public string? TargetAudience { get; init; }
    public decimal? MinPrice { get; init; }
    public decimal? MaxPrice { get; init; }

    [JsonIgnore]
    public bool IsEmpty => this == new SearchFilters();

    public CatalogSearchRequest ToSearchRequest(int limit) => new()
    {
        Category = Category,
        Color = Color,
        Size = Size,
        SizeType = SizeType,
        SizeSystem = SizeSystem,
        TargetAudience = TargetAudience,
        MinPrice = MinPrice,
        MaxPrice = MaxPrice,
        Limit = limit
    };
}

public static class ResultKind
{
    public const string Exact = "exact";
    public const string Alternative = "alternative";
}

/// <summary>A result the user has actually been shown, addressable by its position.</summary>
public sealed record ResultReference(int Position, int VariantId, int ProductId, string Kind);

/// <summary>Mutable per-run state. Persisted in AgentRun.WorkingStateJson.</summary>
public sealed class WorkingState
{
    public SearchFilters Filters { get; set; } = new();
    public Dictionary<string, string> Preferences { get; set; } = [];
    // Incremented whenever hard filters OR soft preferences change; receipts are bound to it.
    public int FilterVersion { get; set; }
    public bool ResetApplied { get; set; }
    // Trusted action from the client (e.g. a "new search" button), not from the model.
    public bool ResetAuthorizedByUser { get; set; }
    public List<ResultReference> PreviousResults { get; set; } = [];
}

public static class ReceiptTool
{
    public const string Search = "search_products";
    public const string Alternatives = "find_alternatives";
    public const string Details = "get_product_details";
    public const string Availability = "check_availability";
}

/// <summary>Provenance of one tool invocation inside one AgentRun.</summary>
public sealed record ToolReceipt
{
    public required string ReceiptId { get; init; }
    public required string Tool { get; init; }
    public int Sequence { get; init; }
    public int FilterVersion { get; init; }
    public required SearchFilters Filters { get; init; }
    public IReadOnlyDictionary<string, string> Preferences { get; init; } = new Dictionary<string, string>();
    public string? Ranking { get; init; }
    public string? RelaxationType { get; init; }
    public CatalogSearchRequest? AppliedConstraint { get; init; }
    public IReadOnlyList<int> VariantIds { get; init; } = [];
    public IReadOnlyList<int> ProductIds { get; init; } = [];
}
