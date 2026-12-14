using SmartShop.Api.Agent;
using SmartShop.Api.DTOs;

namespace SmartShop.Api.Mcp;

public sealed record VariantDetailsResult(string Status, ProductCatalogDto? Product, ProductVariantDto? Variant);

public sealed record AlternativeDifference(
    int VariantId,
    string Type,
    decimal? OriginalPrice,
    decimal? AlternativePrice,
    string? OriginalColor,
    string? AlternativeColor,
    decimal? AmountOverMaximum,
    decimal? PercentOverMaximum);

public sealed record AlternativeProduct(ProductCatalogDto Product, IReadOnlyList<AlternativeDifference> Differences);

public sealed record FindAlternativesResult(
    string RelaxationType,
    CatalogSearchRequest OriginalConstraint,
    CatalogSearchRequest AppliedConstraint,
    IReadOnlyList<AlternativeProduct> Alternatives);

// Session-aware agent tool results (Phase 4). Results are flat variant lists so that each
// returned ID maps to exactly one receipt entry.

public sealed record AgentVariantItem(
    int VariantId,
    int ProductId,
    string Name,
    string CategorySlug,
    string TargetAudience,
    string ColorSlug,
    string ColorNameHe,
    string Size,
    string SizeType,
    decimal Price,
    int StockQuantity,
    // Retrieved catalog text, returned to the agent as grounding context (RAG).
    string Description,
    IReadOnlyList<string> Tags,
    // Cosine similarity to the approved preferences; a ranking signal only, not an attribute claim.
    double? SemanticScore);

// search_products returns distinct products so that a product with many variants cannot crowd out others.
// Every listed variant passed all hard filters; each variant ID maps to exactly one receipt entry.
public sealed record AgentVariantOption(
    int VariantId,
    string ColorSlug,
    string ColorNameHe,
    string Size,
    string SizeType,
    decimal Price,
    int StockQuantity,
    // אותה תווית מלאי שמוצגת בכרטיס (StockLevels): in_stock / low_stock (1-3 יחידות) / out_of_stock.
    string? Availability = null);

public sealed record AgentProductItem(
    int ProductId,
    string Name,
    string CategorySlug,
    string TargetAudience,
    // Retrieved catalog text: the only allowed source of evidence for a soft preference.
    string Description,
    IReadOnlyList<string> Tags,
    // Ranking signals only, never attribute claims. RelevanceScore orders the list.
    double? RelevanceScore,
    double? SemanticScore,
    double? LexicalScore,
    IReadOnlyList<AgentVariantOption> Variants,
    // עובדות מאומתות לניסוח (מחושבות ב-C# באותה לוגיקה של האימות הסופי, PreferenceEvidence):
    // אילו העדפות הטקסט של המוצר תומך בהן ואילו לא, ודרגת ההתאמה הצפויה (matched/partial/unverified; null בלי העדפות).
    IReadOnlyList<string>? SupportedPreferences = null,
    IReadOnlyList<string>? UnsupportedPreferences = null,
    string? ExpectedMatch = null);

public sealed record AgentSearchResult(
    string Status,
    int FilterVersion,
    SearchFilters AppliedFilters,
    IReadOnlyDictionary<string, string> Preferences,
    IReadOnlyList<string> Errors,
    string? ReceiptId,
    IReadOnlyList<AgentProductItem> Results,
    string Ranking = "none",
    int CandidateCount = 0,
    IReadOnlyList<int>? MissingEmbeddingProductIds = null,
    // Products excluded because they were already shown in this search (intent "more").
    int ExcludedShown = 0,
    bool HasMore = false,
    // Filters and preferences removed by this call because they no longer apply (e.g. after a category change).
    IReadOnlyList<string>? DroppedFilters = null,
    // הכוונה שבוצעה בפועל אחרי האכיפה ב-C# (יכולה להיות שונה ממה שהמודל שלח, למשל reset מפורש).
    string Intent = "refine",
    // מספר המוצרים התואמים למסננים הקשיחים (ספירת SQL אמיתית, לא CandidateCount שמוגבל ל-100).
    int TotalMatches = 0,
    // כמה מוצרים שונים יוצגו בחיפוש הזה עד וכולל העמוד הנוכחי (לעימוד ולניסוח; המספר עצמו מוצג בממשק).
    int ShownIncludingThisPage = 0,
    // סיבה מובנית כשהחיפוש לא בוצע או לא התקדם, כדי שהמודל יידע איך לענות:
    //   missing_category  - אין סוג מוצר מהקטלוג בבקשה (למשל פריט שהחנות לא מוכרת, או "משהו יפה").
    //   unknown_category  - המודל ניסה סוג מוצר שאינו בקטלוג.
    //   reset_applied     - איפוס מכוון; אין עדיין מה לחפש.
    //   no_more_results   - intent=more וכל המוצרים כבר הוצגו (מיצוי עימוד, לא "אין התאמות").
    //   no_matches        - חיפוש תקין שבוצע ואין מוצרים שעומדים בכל המסננים.
    string? Reason = null,
    // סוגי המוצרים שהחנות מוכרת (מטבלת Categories), כשהסיבה קשורה לקטגוריה.
    IReadOnlyList<string>? AvailableCategories = null);

public sealed record AgentAlternativeItem(AgentVariantItem Variant, AlternativeDifference Difference);

public sealed record AgentAlternativesResult(
    string Status,
    string RelaxationType,
    SearchFilters OriginalFilters,
    CatalogSearchRequest AppliedConstraint,
    string? ReceiptId,
    IReadOnlyList<AgentAlternativeItem> Alternatives);

public sealed record AgentPositionResult(
    string Status,
    int Position,
    string? ReceiptId,
    ProductCatalogDto? Product,
    ProductVariantDto? Variant);

public sealed record AgentAvailabilityResult(
    string Status,
    int Position,
    string? ReceiptId,
    int? VariantId,
    int? StockQuantity,
    decimal? Price,
    // תווית המלאי כפי שהיא מוצגת ללקוחה, עם ההגדרה האמיתית (StockLevels).
    string? Availability = null);
