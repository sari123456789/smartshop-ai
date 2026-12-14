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

    //יוצרת שיחה חדשה ומחזירה את מזהה הסשן, אסימון הבעלות, ותאריך תפוגה.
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
    //טוענת שיחה קיימת - מחזירה את מצב הסשן, מסננים, העדפות, תוצאות אחרונות, והיסטוריית הודעות. 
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

    // מנהלת שליחת הודעה וקבלת תשובה מהמודל, כולל אימות מול הקטלוג ועדכון הסשן. מחזירה את התשובה המלאה למשתמשת.
    public async Task<ChatResult> ChatAsync(ChatRequest request, string? token, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var startedAt = time.GetTimestamp();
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
            PreviousResults = previousResults,
            // היסטוריית העימוד של החיפוש הנוכחי (סשנים מ-v4: SearchKey=null ורשימה ריקה = אין היסטוריה).
            SearchKey = session.SearchKey,
            ShownProductIds = AgentJson.Deserialize<List<int>>(session.ShownProductIdsJson)
        };
        var run = await runs.CreateAsync(session.Id, session.Version, message, state, cancellationToken);

        var aiRequest = new AiChatRequest(requestId, run.RunId, message, new AiContext(
            filters,
            state.Preferences,
            await LoadHistoryAsync(session.Id, cancellationToken),
            await DescribeResultsAsync(previousResults, cancellationToken),
            session.PendingClarificationJson is null ? null : AgentJson.Deserialize<PendingClarification>(session.PendingClarificationJson).Question));

        // No transaction or lock is held while the AI service (and Gemini) work.
        var aiStarted = time.GetTimestamp();
        var aiResult = await ai.ChatAsync(aiRequest, cancellationToken);
        var aiMs = (long)time.GetElapsedTime(aiStarted).TotalMilliseconds;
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
        List<ToolReceipt> runReceipts;
        long validateMs;
        try
        {
            db.ChangeTracker.Clear();
            completedRun = await runs.GetActiveAsync(run.RunId, session.Id, cancellationToken);
            finalState = AgentJson.Deserialize<WorkingState>(completedRun.WorkingStateJson);
            runReceipts = AgentJson.Deserialize<List<ToolReceipt>>(completedRun.ToolReceiptsJson);
            ApplyExplicitResetWithoutTool(finalState, runReceipts, decision, message, request.ResetSession, run.RunId);
            var validateStarted = time.GetTimestamp();
            validated = await validator.ValidateAsync(finalState, runReceipts, decision, cancellationToken, message);
            validateMs = (long)time.GetElapsedTime(validateStarted).TotalMilliseconds;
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

        // מדדי ניסוח: מקור הטקסט וקוד סיבה קבוע. לעולם לא הטקסט של המשתמשת או של המודל.
        logger.LogInformation(
            "Run {RunId} answered: type={ResponseType} messageSource={MessageSource} fallbackReason={FallbackReason} idsRecovered={IdsRecovered} products={Products} alternatives={Alternatives} modelCalls={ModelCalls} inputTokens={InputTokens} outputTokens={OutputTokens} durationMs={DurationMs} aiMs={AiMs} modelMs={ModelMs} toolMs={ToolMs} mcpLoadMs={McpLoadMs} validateMs={ValidateMs}",
            run.RunId, validated.ResponseType, validated.MessageSource, validated.FallbackReason ?? "none", decision.IdsRecovered ?? "none",
            validated.Products.Count, validated.Alternatives.Count,
            decision.ModelCalls, decision.InputTokens, decision.OutputTokens, (long)time.GetElapsedTime(startedAt).TotalMilliseconds,
            aiMs, decision.ModelMs, decision.ToolMs, decision.McpLoadMs, validateMs);
        var publicMessage = (aiMode == "mock" ? MockLabel : "") + validated.Message;
        // מה נשמר כמצב החיפוש של השיחה: רק מצב שנבע מחיפוש שבוצע בפועל ושהתשובה הסופית נשענת עליו.
        // מצב ביניים (חיפוש שרץ ואז תשובה conversational/out_of_scope/פרטי מוצר) לא נשמר - נשאר המצב הקודם.
        if (!ShouldPersistSearchState(finalState, runReceipts, validated))
        {
            finalState.Filters = filters;
            finalState.Preferences = state.Preferences;
        }
        else if (finalState.ResetApplied && validated.Page is null)
        {
            // איפוס שאושר בלי חיפוש אחריו: גם העימוד והתוצאות הקודמות מתאפסים, כדי ש"עוד" או "מוצר 2" לא יתייחסו לחיפוש הישן.
            validated = validated with { Page = new SearchPage(null, [], Restart: true), NewResults = validated.NewResults ?? [] };
        }
        var commitStarted = time.GetTimestamp();
        var committedVersion = await CommitAsync(completedRun, finalState, validated, message, publicMessage, cancellationToken);
        logger.LogInformation("Run {RunId} committed: ok={Committed} commitMs={CommitMs}", run.RunId, committedVersion is not null,
            (long)time.GetElapsedTime(commitStarted).TotalMilliseconds);
        if (committedVersion is null)
        {
            await runs.MarkFailedAsync(run.RunId, CancellationToken.None);
            return Error(409, requestId, session.Id, filters, "session_conflict", "השיחה עודכנה במקביל. רעננו ונסו שוב.", aiMode);
        }

        return new ChatResult(200, new ChatResponse(
            requestId, session.Id, committedVersion, validated.ResponseType, publicMessage, finalState.Filters,
            validated.Products, validated.Alternatives,
            validated.ClarificationQuestion is null ? null : new ClarificationDto(validated.ClarificationQuestion),
            null, aiMode, finalState.Preferences, validated.Summary, validated.MessageSource));
    }

    //מחזירה את תוצאות החיפוש האחרונות, מסננים, והעד
    /// <summary>
    /// איפוס בלי קריאה לכלי: אם הלקוחה ביקשה במפורש להתחיל מחדש (כפתור "שיחה חדשה" שמסמן ResetSession, או ביטוי איפוס
    /// שנאמר בחיוב - IntentCues.IsReset, מודע לשלילה), והמודל לא הריץ חיפוש וענה reset / הבהרה / תשובה שיחתית -
    /// C# מבצע את האיפוס בעצמו. (נמצא בפרודקשן: "בואי נתחיל חיפוש חדש" נענה בהבהרה, והמסננים הישנים נשארו.)
    /// כשהמודל כן הריץ חיפוש, האיפוס כבר נאכף בתוך FilterPatcher, ואין צורך לגעת.
    /// </summary>
    private void ApplyExplicitResetWithoutTool(WorkingState state, IReadOnlyList<ToolReceipt> receipts, AiChatResponse decision,
        string message, bool resetSession, Guid runId)
    {
        if (state.ResetApplied || receipts.Any(receipt => receipt.Tool == ReceiptTool.Search)
            || decision.ResponseType is not (ResponseTypes.Reset or ResponseTypes.Clarification or ResponseTypes.Conversational)
            || !(resetSession || IntentCues.IsReset(message)))
        {
            return;
        }
        state.Filters = new SearchFilters();
        state.Preferences = [];
        state.ResetApplied = true;
        state.FilterVersion++;
        logger.LogInformation("Run {RunId}: explicit reset applied without a tool call (responseType={ResponseType})", runId, decision.ResponseType);
    }

    /// <summary>
    /// כלל השמירה של מצב החיפוש (מסננים והעדפות):
    ///   - reset: נשמר (איפוס מכוון).
    ///   - recommendations / alternatives / no_matches / clarification: נשמר רק אם בתור הזה רץ חיפוש תקין שהמצב הנוכחי
    ///     הוא תוצאתו (קבלה עם אותו FilterVersion). כך חיפוש תקין ללא תוצאות שומר את המסננים, וחיפוש שנדחה או לא בוצע - לא.
    ///   - כל השאר (conversational, out_of_scope, product_details, availability): לא נשמר - אלה לא בקשות לשנות את החיפוש.
    /// </summary>
    private static bool ShouldPersistSearchState(WorkingState state, IReadOnlyList<ToolReceipt> receipts, ValidatedDecision decision) =>
        decision.ResponseType == ResponseTypes.Reset
        // איפוס שאושר בתור (בכלי, או דטרמיניסטית לפי ההודעה) ואחריו שאלת "מה לחפש?" או תשובה שיחתית - האיפוס נשמר.
        || (state.ResetApplied && decision.ResponseType is ResponseTypes.Clarification or ResponseTypes.Conversational)
        || (decision.ResponseType is ResponseTypes.Recommendations or ResponseTypes.Alternatives or ResponseTypes.NoMatches or ResponseTypes.Clarification
            && receipts.Any(receipt => receipt.Tool == ReceiptTool.Search && receipt.FilterVersion == state.FilterVersion));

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
        if (decision.Page is not null)
        {
            // מתעדכן רק כאן - אחרי אימות מלא, ובאותה טרנזקציה עם בדיקת ה-Version. תור שנכשל לא מגיע לכאן.
            // מחושב מול המצב שה-Run של הסשן הזה נטען ממנו (state), כך שהיסטוריה של סשן אחר לא מתערבבת.
            session.ShownProductIdsJson = AgentJson.Serialize(decision.Page.Merge(state.SearchKey, state.ShownProductIds));
            session.SearchKey = decision.Page.SearchKey;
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
