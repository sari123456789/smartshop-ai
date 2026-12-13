using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.Models;

namespace SmartShop.Api.Agent;

public sealed record DevAgentRunRequest(string Message, SearchFilters? Filters, List<ResultReference>? PreviousResults);

public sealed record DevAgentRunResponse(Guid RunId, Guid SessionId);

/// <summary>
/// Creates a throwaway session plus an active run for MCP smoke tests. Mapped only in Development,
/// where Kestrel listens on 127.0.0.1; it must never be mapped in a deployed environment.
/// </summary>
public static class DevAgentRuns
{
    public static async Task<IResult> CreateAsync(DevAgentRunRequest request, SmartShopDbContext db, AgentRunStore runs, TimeProvider time, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > ChatLimits.MaxMessageChars)
        {
            return Results.BadRequest();
        }
        var now = time.GetUtcNow();
        var session = new ChatSession
        {
            Id = Guid.NewGuid(),
            OwnerTokenHash = SessionTokens.Create().Hash,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + TimeSpan.FromHours(1)
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        var state = new WorkingState { Filters = request.Filters ?? new SearchFilters(), PreviousResults = request.PreviousResults ?? [] };
        var run = await runs.CreateAsync(session.Id, session.Version, request.Message, state, cancellationToken);
        return Results.Ok(new DevAgentRunResponse(run.RunId, session.Id));
    }
}
