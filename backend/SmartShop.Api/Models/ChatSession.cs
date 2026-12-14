namespace SmartShop.Api.Models;

public sealed class ChatSession
{
    public Guid Id { get; set; }
    // SHA-256 of the anonymous owner token; the token itself is never stored.
    public required string OwnerTokenHash { get; set; }
    public string FiltersJson { get; set; } = "{}";
    public string PreferencesJson { get; set; } = "{}";
    public string LastResultsJson { get; set; } = "[]";
    public string? PendingClarificationJson { get; set; }
    // עימוד (Pagination) של החיפוש הנוכחי בשיחה:
    // SearchKey - "טביעת אצבע" של המסננים וההעדפות שעליהם בוצע החיפוש (null = עוד לא הוצגו תוצאות חיפוש).
    // ShownProductIdsJson - כל מזהי המוצרים שהוצגו ללקוחה בפועל באותו חיפוש, לאורך כל העמודים.
    // שינוי אמיתי במסננים/בהעדפות משנה את המפתח, ולכן ההיסטוריה מתאפסת אוטומטית.
    public string? SearchKey { get; set; }
    public string ShownProductIdsJson { get; set; } = "[]";
    // Optimistic concurrency token, incremented on every committed turn.
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public ICollection<ChatMessage> Messages { get; } = new List<ChatMessage>();
}

public sealed class ChatMessage
{
    public long Id { get; set; }
    public Guid SessionId { get; set; }
    public required string Role { get; set; }
    public required string Content { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public ChatSession Session { get; set; } = null!;
}

public static class AgentRunStatus
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

public sealed class AgentRun
{
    public Guid RunId { get; set; }
    public Guid SessionId { get; set; }
    // Session version the run started from; the final commit requires it to be unchanged.
    public int SessionVersion { get; set; }
    public required string UserMessage { get; set; }
    public required string WorkingStateJson { get; set; }
    public string ToolReceiptsJson { get; set; } = "[]";
    public string Status { get; set; } = AgentRunStatus.Active;
    // Concurrency token for parallel tool calls that update the same run.
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
