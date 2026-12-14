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

/// <summary>
/// Approved hard filters. Every filter applies to the same product variant.
///
/// היקף הקטגוריות (מקור אמת אחד):
///   Categories     - קבוצת סוגי המוצרים (מערך, מנורמל: ללא כפילויות, ממוין). null = טרם הוגדר סוג מוצר.
///   AllCategories  - חיפוש מפורש בכל הקטלוג ("כל המוצרים השחורים עד 200"). שונה מ"טרם הוגדר".
/// Category הוא שדה תאימות בלבד: בקריאה הוא ממפה סשן ישן ({"category":"shoes"}) ל-Categories=["shoes"], ובכתיבה הוא
/// נכתב רק כשיש קטגוריה אחת - כך גרסה קודמת (Rollback) ממשיכה לקרוא סשנים חד-קטגוריים. אין לו ערך משלו.
/// </summary>
public sealed record SearchFilters
{
    private readonly IReadOnlyList<string>? _categories;

    public IReadOnlyList<string>? Categories
    {
        get => _categories;
        init => _categories = NormalizeCategories(value);
    }

    public bool AllCategories { get; init; }

    /// <summary>תאימות JSON לסשנים ולגרסאות עם קטגוריה יחידה. ערך null בקריאה אינו מוחק את Categories.</summary>
    public string? Category
    {
        get => _categories is [var single] ? single : null;
        init
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _categories = NormalizeCategories([value]);
            }
        }
    }

    public string? Color { get; init; }
    public string? Size { get; init; }
    public string? SizeType { get; init; }
    public string? SizeSystem { get; init; }
    public string? TargetAudience { get; init; }
    public decimal? MinPrice { get; init; }
    public decimal? MaxPrice { get; init; }

    [JsonIgnore]
    public bool IsEmpty => this == new SearchFilters();

    /// <summary>האם הוגדר היקף לחיפוש: סוג מוצר אחד או יותר, או כל הקטלוג במפורש. בלי היקף - החיפוש לא רץ.</summary>
    [JsonIgnore]
    public bool HasScope => AllCategories || _categories is { Count: > 0 };

    /// <summary>האם מוצר מקטגוריה זו נכלל בהיקף.</summary>
    public bool IncludesCategory(string categorySlug) => AllCategories || (_categories?.Contains(categorySlug) ?? true);

    public CatalogSearchRequest ToSearchRequest(int limit) => new()
    {
        Categories = AllCategories ? null : _categories,
        Color = Color,
        Size = Size,
        SizeType = SizeType,
        SizeSystem = SizeSystem,
        TargetAudience = TargetAudience,
        MinPrice = MinPrice,
        MaxPrice = MaxPrice,
        Limit = limit
    };

    // השוואה לפי תוכן: אותה קבוצת קטגוריות בכל סדר = אותם מסננים (המערך מנורמל, ולכן משווים איבר-איבר).
    public bool Equals(SearchFilters? other) =>
        other is not null
        && AllCategories == other.AllCategories
        && (_categories ?? []).SequenceEqual(other._categories ?? [], StringComparer.Ordinal)
        && Color == other.Color && Size == other.Size && SizeType == other.SizeType && SizeSystem == other.SizeSystem
        && TargetAudience == other.TargetAudience && MinPrice == other.MinPrice && MaxPrice == other.MaxPrice;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(AllCategories);
        foreach (var category in _categories ?? [])
        {
            hash.Add(category, StringComparer.Ordinal);
        }
        hash.Add(Color);
        hash.Add(Size);
        hash.Add(SizeType);
        hash.Add(SizeSystem);
        hash.Add(TargetAudience);
        hash.Add(MinPrice);
        hash.Add(MaxPrice);
        return hash.ToHashCode();
    }

    private static IReadOnlyList<string>? NormalizeCategories(IEnumerable<string>? values)
    {
        var normalized = values?.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return normalized is { Length: > 0 } ? normalized : null;
    }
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
    // עימוד: מפתח החיפוש ששמור בסשן ורשימת המוצרים שכבר הוצגו בו (נטענים מ-Sessions בתחילת התור).
    // הכלי search_products קורא אותם כדי לממש intent=more; הם מתעדכנים רק אחרי אימות התשובה (ChatService.CommitAsync).
    public string? SearchKey { get; set; }
    public List<int> ShownProductIds { get; set; } = [];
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
    // פרטי עימוד של קבלת חיפוש: הכוונה שבוצעה, מפתח החיפוש, כמה מוצרים הוחרגו כי כבר הוצגו,
    // וכמה מוצרים בסך הכול עומדים במסננים הקשיחים (ספירה אמיתית ב-SQL, לא מוגבלת ל-100 מועמדים).
    public string? Intent { get; init; }
    public string? SearchKey { get; init; }
    public int ExcludedCount { get; init; }
    public int TotalMatches { get; init; }
    // דרגת ההתאמה הצפויה לכל מוצר (ProductId -> matched/partial/unverified) כפי שנמסרה למודל בזמן החיפוש.
    // הולידטור משווה אליה: אם הדרגה הסופית ירדה, הניסוח שהמודל כתב כבר לא מדויק -> Fallback.
    public Dictionary<int, string> ExpectedMatches { get; init; } = [];
}

/// <summary>
/// מפתח חיפוש (Search key): "טביעת אצבע" דטרמיניסטית של המסננים הקשיחים וההעדפות הרכות.
/// שני חיפושים עם אותם מסננים והעדפות מקבלים אותו מפתח; כל שינוי אמיתי - מפתח אחר.
/// כך העימוד קשור למצב החיפוש: "עוד" מחריג רק מוצרים שהוצגו באותו חיפוש בדיוק.
/// </summary>
/// <summary>קודי הסיבה המובנים שמוחזרים ב-AgentSearchResult.Reason (ראו את ההסבר בחוזה).</summary>
public static class SearchReasons
{
    public const string MissingCategory = "missing_category";
    public const string UnknownCategory = "unknown_category";
    public const string ResetApplied = "reset_applied";
    public const string NoMoreResults = "no_more_results";
    public const string NoMatches = "no_matches";
}

/// <summary>
/// ההגדרה האמיתית של רמות המלאי - מקור אחד לכרטיס שמוצג ללקוחה ולתוצאות הכלים שהמודל מקבל,
/// כדי שהמודל יסביר "מלאי מוגבל" לפי אותו כלל שהממשק מציג.
/// </summary>
public static class StockLevels
{
    public const int LowStockMax = 3;

    public static string Of(int quantity) => quantity <= 0 ? "out_of_stock" : quantity <= LowStockMax ? "low_stock" : "in_stock";
}

public static class SearchKeys
{
    public static string For(SearchFilters filters, IReadOnlyDictionary<string, string> preferences)
    {
        // מיון ההעדפות לפי מפתח - כדי שסדר ההכנסה למילון לא ישנה את המפתח.
        var canonical = AgentJson.Serialize(new { filters, preferences = preferences.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray() });
        // SHA-256 כ-hex: 64 תווים, תואם לאורך העמודה בטבלה.
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
