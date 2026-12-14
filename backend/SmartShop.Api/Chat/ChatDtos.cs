using System.ComponentModel.DataAnnotations;
using SmartShop.Api.Agent;

namespace SmartShop.Api.Chat;

public static class ResponseTypes
{
    public const string Recommendations = "recommendations";
    public const string Alternatives = "alternatives";
    public const string ProductDetails = "product_details";
    public const string Availability = "availability";
    public const string Clarification = "clarification";
    public const string NoMatches = "no_matches";
    public const string OutOfScope = "out_of_scope";
    public const string Reset = "reset";
    // ברכה, תודה ושיחה קצרה בלי חיפוש: טקסט של Gemini בלבד, בלי מוצרים.
    public const string Conversational = "conversational";
    public const string Error = "error";
}

// Public API contracts.

public sealed record CreateSessionResponse(Guid SessionId, string SessionToken, DateTimeOffset ExpiresAt);

public sealed record MessageDto(string Role, string Content, DateTimeOffset CreatedAt);

public sealed record SessionStateResponse(
    Guid SessionId,
    int Version,
    SearchFilters AppliedFilters,
    IReadOnlyDictionary<string, string> Preferences,
    IReadOnlyList<ResultReference> LastResults,
    IReadOnlyList<MessageDto> Messages,
    DateTimeOffset ExpiresAt);

public sealed class ChatRequest
{
    [Required]
    public Guid SessionId { get; init; }

    [Required, MinLength(1), MaxLength(ChatLimits.MaxMessageChars)]
    public string Message { get; init; } = "";

    // Trusted UI action ("new search" button) that authorizes a reset without relying on the model.
    public bool ResetSession { get; init; }
}

public sealed record ProductCard(
    int Position,
    int ProductId,
    int VariantId,
    string Name,
    string Description,
    string Category,
    string Color,
    string ColorHex,
    string Size,
    decimal Price,
    string Availability,
    string? ImagePath,
    string? Difference,
    // Only when soft preferences are active: "matched" (every preference verified), "partial" (some) or "unverified" (none).
    string? PreferenceMatch = null,
    // The verified catalog text (description or tag) that supports the preference; never model-written.
    string? MatchReason = null,
    // לכל העדפה בנפרד: אילו העדפות אומתו מול טקסט המוצר ואילו לא (הערכים הם ההעדפות המאושרות של השיחה).
    IReadOnlyList<string>? VerifiedPreferences = null,
    IReadOnlyList<string>? UnverifiedPreferences = null,
    // הראיה לכל העדפה שאומתה: ההעדפה והציטוט מטקסט המוצר שהוכיח אותה (מקטלוג, לא מהמודל).
    IReadOnlyList<PreferenceEvidenceItem>? Evidence = null,
    // וריאנטים נוספים של אותו מוצר (בחלופות): כרטיס אחד למוצר, והאפשרויות האחרות מפורטות בתוכו.
    IReadOnlyList<VariantChoice>? OtherOptions = null);

public sealed record PreferenceEvidenceItem(string Preference, string Quote);

/// <summary>וריאנט נוסף של מוצר שמוצג בכרטיס: צבע, מידה, מחיר, מלאי וההבדל מהבקשה (בחלופות).</summary>
public sealed record VariantChoice(int VariantId, string Color, string Size, decimal Price, string Availability, string? Difference);

public static class PreferenceMatches
{
    public const string Matched = "matched";
    // חלק מההעדפות אומתו וחלק לא: מוצג כחלופה, עם פירוט מה אומת.
    public const string Partial = "partial";
    public const string Unverified = "unverified";
}

public sealed record ClarificationDto(string Question);

public sealed record ErrorDto(string Code, string Message);

public sealed record ChatResponse(
    string RequestId,
    Guid SessionId,
    int? SessionVersion,
    string ResponseType,
    string Message,
    SearchFilters AppliedFilters,
    IReadOnlyList<ProductCard> Products,
    IReadOnlyList<ProductCard> Alternatives,
    ClarificationDto? Clarification,
    ErrorDto? Error,
    string AiMode,
    // Approved soft preferences; they only rank results and are not verified product attributes.
    IReadOnlyDictionary<string, string>? AppliedPreferences = null,
    // עובדות העימוד לממשק (מוצג בנפרד מהטקסט). null כשאין חיפוש בתור הזה.
    ResultSummary? ResultSummary = null,
    // מקור הטקסט: "model" (Gemini, עבר את השומר) או "fallback" (ניסוח דטרמיניסטי).
    string? MessageSource = null);

/// <summary>Shown = מוצרים שונים שהוצגו בחיפוש הזה עד עכשיו; Total = כל ההתאמות למסננים; HasMore = יש עוד להציג.</summary>
public sealed record ResultSummary(int Shown, int Total, bool HasMore);

// Internal contract with the Python AI service. The owner token is never part of it.

public sealed record AiHistoryMessage(string Role, string Content);

public sealed record AiResultReference(int Position, string Name, string Color, string Size, string Kind);

public sealed record AiContext(
    SearchFilters ApprovedFilters,
    IReadOnlyDictionary<string, string> Preferences,
    IReadOnlyList<AiHistoryMessage> History,
    IReadOnlyList<AiResultReference> PreviousResults,
    string? PendingClarification);

public sealed record AiChatRequest(string RequestId, Guid RunId, string Message, AiContext Context);

public sealed record AiChatResponse
{
    public string RequestId { get; init; } = "";
    public string AiMode { get; init; } = "";
    public string ResponseType { get; init; } = "";
    public string Message { get; init; } = "";
    public List<int> RecommendedVariantIds { get; init; } = [];
    public List<int> AlternativeVariantIds { get; init; } = [];
    public List<int> ReferencedVariantIds { get; init; } = [];
    // Model-proposed support for soft preferences: a quote from the recommended product's own catalog text.
    public List<RecommendationEvidence> RecommendationEvidence { get; init; } = [];
    public string? ErrorCode { get; init; }
    // מדדים מה-AI service (ללוג בלבד): מספר קריאות למודל וטוקנים, כשהם זמינים.
    public int ModelCalls { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    // "dropped" / "substituted" כשה-AI service התאושש ממזהים לא מורשים (מתוך אסמכתה תקפה בלבד). null = לא קרה.
    public string? IdsRecovered { get; init; }
    // מדידות זמן מה-AI service (ms): סך הקריאות למודל, סך הכלים, טעינת רשימת כלי MCP. ללוג בלבד.
    public int ModelMs { get; init; }
    public int ToolMs { get; init; }
    public int McpLoadMs { get; init; }
}

// ראיה מפורשת: לאיזה מוצר (VariantId), לאיזו העדפה (PreferenceKey, למשל "preference.feature"), ואיזה ציטוט.
// PreferenceKey ריק = פורמט ישן (v4): הציטוט נבדק מול כל העדפה בנפרד, ועדיין חייב לכסות כל אחת לחוד.
public sealed record RecommendationEvidence(int VariantId, string Quote, string? PreferenceKey = null);

public static class ChatLimits
{
    public const int MaxMessageChars = 1000;
    public const int MaxHistoryMessages = 10;
    public const int MaxHistoryMessageChars = 500;
    public const int MaxClarificationChars = 300;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);
}
