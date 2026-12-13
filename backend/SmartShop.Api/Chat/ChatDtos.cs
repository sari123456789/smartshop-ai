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
    // Only when soft preferences are active: "matched" (verified catalog evidence) or "unverified".
    string? PreferenceMatch = null,
    // The verified catalog text (description or tag) that supports the preference; never model-written.
    string? MatchReason = null);

public static class PreferenceMatches
{
    public const string Matched = "matched";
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
    IReadOnlyDictionary<string, string>? AppliedPreferences = null);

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
}

public sealed record RecommendationEvidence(int VariantId, string Quote);

public static class ChatLimits
{
    public const int MaxMessageChars = 1000;
    public const int MaxHistoryMessages = 10;
    public const int MaxHistoryMessageChars = 500;
    public const int MaxClarificationChars = 300;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);
}
