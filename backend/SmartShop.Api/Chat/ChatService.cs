using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Agent;
using SmartShop.Api.Data;
using SmartShop.Api.Models;

namespace SmartShop.Api.Chat;

public sealed record ChatResult(int StatusCode, ChatResponse Response);

/// <summary>
/// Owns the conversation: authorizes the caller, opens an AgentRun, calls the AI service without holding
/// any transaction, validates the provisional decision, and commits approved state with optimistic concurrency.
/// </summary>
public sealed class ChatService(
    SmartShopDbContext db,
    AgentRunStore runs,
    IAiClient ai,
    FinalResponseValidator validator,
    TimeProvider time,
    ILogger<ChatService> logger)
{
    private const string MockLabel = "[מצב בדיקה – מודל דטרמיניסטי] ";

    public async Task<CreateSessionResponse> CreateSessionAsync(CancellationToken cancellationToken)
    {
        var (token, hash) = SessionTokens.Create();
        var now = time.GetUtcNow();
        var session = new ChatSession
        {
            Id = Guid.NewGuid(),
            OwnerTokenHash = hash,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + ChatLimits.SessionLifetime
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return new CreateSessionResponse(session.Id, token, session.ExpiresAt);
    }

    public async Task<SessionStateResponse?> GetSessionAsync(Guid sessionId, string? token, CancellationToken cancellationToken)
    {
        var session = await FindOwnedSessionAsync(sessionId, token, cancellationToken);
        if (session is null)
        {
            return null;
        }
        var messages = await db.ChatMessages.AsNoTracking()
            .Where(message => message.SessionId == sessionId)
            .OrderByDescending(message => message.Id)
            .Take(50)
            .OrderBy(message => message.Id)
            .Select(message => new MessageDto(message.Role, message.Content, message.CreatedAt))
            .ToListAsync(cancellationToken);
        return new SessionStateResponse(
            session.Id,
            session.Version,
            AgentJson.Deserialize<SearchFilters>(session.FiltersJson),
            AgentJson.Deserialize<Dictionary<string, string>>(session.PreferencesJson),
            AgentJson.Deserialize<List<ResultReference>>(session.LastResultsJson),
            messages,
            session.ExpiresAt);
    }

    public async Task<ChatResult> ChatAsync(ChatRequest request, string? token, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var message = request.Message.Trim();
        var session = await FindOwnedSessionAsync(request.SessionId, token, cancellationToken);
        if (session is null)
        {
            // Same answer for "missing" and "not yours", so session IDs cannot be probed.
            return Error(404, requestId, request.SessionId, new SearchFilters(), "session_not_found", "השיחה לא נמצאה או שפג תוקפה.", null);
        }

        var filters = AgentJson.Deserialize<SearchFilters>(session.FiltersJson);
        if (message.Length == 0)
        {
            return Error(400, requestId, session.Id, filters, "invalid_message", "ההודעה ריקה.", null);
        }

        var previousResults = AgentJson.Deserialize<List<ResultReference>>(session.LastResultsJson);
        var state = new WorkingState
        {
            Filters = filters,
            Preferences = AgentJson.Deserialize<Dictionary<string, string>>(session.PreferencesJson),
            ResetAuthorizedByUser = request.ResetSession,
            PreviousResults = previousResults
        };
        var run = await runs.CreateAsync(session.Id, session.Version, message, state, cancellationToken);

        var aiRequest = new AiChatRequest(requestId, run.RunId, message, new AiContext(
            filters,
            state.Preferences,
            await LoadHistoryAsync(session.Id, cancellationToken),
            await DescribeResultsAsync(previousResults, cancellationToken),
            session.PendingClarificationJson is null ? null : AgentJson.Deserialize<PendingClarification>(session.PendingClarificationJson).Question));

        // No transaction or lock is held while the AI service (and Gemini) work.
        var aiResult = await ai.ChatAsync(aiRequest, cancellationToken);
        if (!aiResult.IsSuccess)
        {
            await runs.MarkFailedAsync(run.RunId, CancellationToken.None);
            var (status, code, text) = MapAiError(aiResult.ErrorCode);
            return Error(status, requestId, session.Id, filters, code, text, aiResult.AiMode);
        }

        var decision = aiResult.Response!;
        var aiMode = decision.AiMode is "mock" or "vertex" ? decision.AiMode : "unknown";
        ValidatedDecision validated;
        AgentRun completedRun;
        WorkingState finalState;
        try
        {
            db.ChangeTracker.Clear();
            completedRun = await runs.GetActiveAsync(run.RunId, session.Id, cancellationToken);
            finalState = AgentJson.Deserialize<WorkingState>(completedRun.WorkingStateJson);
            var receipts = AgentJson.Deserialize<List<ToolReceipt>>(completedRun.ToolReceiptsJson);
            validated = await validator.ValidateAsync(finalState, receipts, decision, cancellationToken);
        }
        catch (AgentRunNotAuthorizedException)
        {
            await runs.MarkFailedAsync(run.RunId, CancellationToken.None);
            return Error(504, requestId, session.Id, filters, "timeout", "הבקשה ארכה זמן רב מדי. נסו שוב.", aiMode);
        }
        catch (ResponseValidationException exception)
        {
            logger.LogWarning("Run {RunId} rejected: {Reason}", run.RunId, exception.Message);
            await runs.MarkFailedAsync(run.RunId, CancellationToken.None);
            return Error(502, requestId, session.Id, filters, "validation_failed", "לא ניתן היה לאמת את התשובה מול הקטלוג, ולכן היא לא הוצגה.", aiMode);
        }

        var publicMessage = (aiMode == "mock" ? MockLabel : "") + validated.Message;
        var committedVersion = await CommitAsync(completedRun, finalState, validated, message, publicMessage, cancellationToken);
        if (committedVersion is null)
        {
            await runs.MarkFailedAsync(run.RunId, CancellationToken.None);
            return Error(409, requestId, session.Id, filters, "session_conflict", "השיחה עודכנה במקביל. רעננו ונסו שוב.", aiMode);
        }

        return new ChatResult(200, new ChatResponse(
            requestId, session.Id, committedVersion, validated.ResponseType, publicMessage, finalState.Filters,
            validated.Products, validated.Alternatives,
            validated.ClarificationQuestion is null ? null : new ClarificationDto(validated.ClarificationQuestion),
            null, aiMode, finalState.Preferences));
    }

    /// <summary>Commits the turn atomically, only if the session is still at the version the run started from.</summary>
    private async Task<int?> CommitAsync(AgentRun run, WorkingState state, ValidatedDecision decision, string userMessage, string assistantMessage, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var session = await db.ChatSessions.SingleOrDefaultAsync(item => item.Id == run.SessionId, cancellationToken);
        var trackedRun = await db.AgentRuns.SingleOrDefaultAsync(item => item.RunId == run.RunId, cancellationToken);
        if (session is null || trackedRun is null || trackedRun.Status != AgentRunStatus.Active)
        {
            return null;
        }

        var now = time.GetUtcNow();
        db.Entry(session).Property(item => item.Version).OriginalValue = run.SessionVersion;
        session.Version = run.SessionVersion + 1;
        session.FiltersJson = AgentJson.Serialize(state.Filters);
        session.PreferencesJson = AgentJson.Serialize(state.Preferences);
        if (decision.NewResults is not null)
        {
            session.LastResultsJson = AgentJson.Serialize(decision.NewResults);
        }
        session.PendingClarificationJson = decision.ClarificationQuestion is null
            ? null
            : AgentJson.Serialize(new PendingClarification(decision.ClarificationQuestion, now));
        session.UpdatedAt = now;
        session.ExpiresAt = now + ChatLimits.SessionLifetime;
        trackedRun.Status = AgentRunStatus.Completed;
        db.ChatMessages.Add(new ChatMessage { SessionId = session.Id, Role = "user", Content = userMessage, CreatedAt = now });
        db.ChatMessages.Add(new ChatMessage { SessionId = session.Id, Role = "assistant", Content = assistantMessage, CreatedAt = now });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return session.Version;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return null;
        }
    }

    private async Task<ChatSession?> FindOwnedSessionAsync(Guid sessionId, string? token, CancellationToken cancellationToken)
    {
        var session = await db.ChatSessions.AsNoTracking().SingleOrDefaultAsync(item => item.Id == sessionId, cancellationToken);
        return session is not null && session.ExpiresAt > time.GetUtcNow() && SessionTokens.Verify(token, session.OwnerTokenHash)
            ? session
            : null;
    }

    private async Task<List<AiHistoryMessage>> LoadHistoryAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var recent = await db.ChatMessages.AsNoTracking()
            .Where(message => message.SessionId == sessionId)
            .OrderByDescending(message => message.Id)
            .Take(ChatLimits.MaxHistoryMessages)
            .Select(message => new { message.Role, message.Content })
            .ToListAsync(cancellationToken);
        recent.Reverse();
        return recent
            .Select(message => new AiHistoryMessage(message.Role, message.Content.Length > ChatLimits.MaxHistoryMessageChars
                ? message.Content[..ChatLimits.MaxHistoryMessageChars]
                : message.Content))
            .ToList();
    }

    private async Task<List<AiResultReference>> DescribeResultsAsync(IReadOnlyList<ResultReference> results, CancellationToken cancellationToken)
    {
        var descriptions = new List<AiResultReference>();
        foreach (var reference in results)
        {
            var details = await VariantLookup.FindAsync(db, reference.VariantId, cancellationToken);
            if (details.Product is not null && details.Variant is not null)
            {
                descriptions.Add(new AiResultReference(reference.Position, details.Product.Name, details.Variant.ColorNameHe, details.Variant.Size, reference.Kind));
            }
        }
        return descriptions;
    }

    private static (int Status, string Code, string Message) MapAiError(string? code) => code switch
    {
        "timeout" => (504, "timeout", "הבקשה ארכה זמן רב מדי. נסו שוב."),
        "mcp_unavailable" => (503, "catalog_unavailable", "שירות הקטלוג אינו זמין כרגע."),
        "model_unavailable" => (503, "model_unavailable", "מודל ה-AI אינו זמין כרגע."),
        "validation_failed" => (502, "validation_failed", "לא ניתן היה לאמת את התשובה מול הקטלוג, ולכן היא לא הוצגה."),
        "limit_exceeded" => (502, "limit_exceeded", "לא הצלחתי להשלים את הבקשה. נסו לנסח אותה מחדש."),
        _ => (503, "ai_unavailable", "שירות ה-AI אינו זמין כרגע.")
    };

    private static ChatResult Error(int status, string requestId, Guid sessionId, SearchFilters filters, string code, string message, string? aiMode) =>
        new(status, new ChatResponse(requestId, sessionId, null, ResponseTypes.Error, message, filters, [], [], null,
            new ErrorDto(code, message), aiMode ?? "unknown"));

    private sealed record PendingClarification(string Question, DateTimeOffset CreatedAt)
    {
        public PendingClarification() : this("", default) { }
    }
}
