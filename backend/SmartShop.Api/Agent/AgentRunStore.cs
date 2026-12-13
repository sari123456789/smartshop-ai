using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using SmartShop.Api.Models;

namespace SmartShop.Api.Agent;

public sealed class AgentRunNotAuthorizedException() : Exception("The agent run is missing, expired, completed or bound to another session.");

/// <summary>
/// Short-lived execution records. Expired runs are deleted opportunistically when new runs are created;
/// a production deployment should also run a scheduled cleanup (e.g. Cloud Scheduler) for idle periods.
/// </summary>
public sealed class AgentRunStore(SmartShopDbContext db, TimeProvider time)
{
    public static readonly TimeSpan RunLifetime = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RetainExpiredRuns = TimeSpan.FromHours(1);
    private const int MaxUpdateAttempts = 4;

    public async Task<AgentRun> CreateAsync(Guid sessionId, int sessionVersion, string userMessage, WorkingState state, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await db.AgentRuns.Where(run => run.ExpiresAt < now - RetainExpiredRuns).ExecuteDeleteAsync(cancellationToken);

        var run = new AgentRun
        {
            RunId = Guid.NewGuid(),
            SessionId = sessionId,
            SessionVersion = sessionVersion,
            UserMessage = userMessage,
            WorkingStateJson = AgentJson.Serialize(state),
            CreatedAt = now,
            ExpiresAt = now + RunLifetime
        };
        db.AgentRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return run;
    }

    /// <summary>Loads a run that is active, unexpired and (optionally) bound to the expected session.</summary>
    public async Task<AgentRun> GetActiveAsync(Guid runId, Guid? expectedSessionId, CancellationToken cancellationToken)
    {
        var run = await db.AgentRuns.SingleOrDefaultAsync(item => item.RunId == runId, cancellationToken);
        if (run is null
            || run.Status != AgentRunStatus.Active
            || run.ExpiresAt <= time.GetUtcNow()
            || (expectedSessionId.HasValue && run.SessionId != expectedSessionId))
        {
            throw new AgentRunNotAuthorizedException();
        }
        return run;
    }

    /// <summary>Applies a mutation to the run's working state and receipts with optimistic retries.</summary>
    public async Task<T> UpdateAsync<T>(Guid runId, Func<AgentRun, WorkingState, List<ToolReceipt>, Task<T>> mutate, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var run = await GetActiveAsync(runId, null, cancellationToken);
            var state = AgentJson.Deserialize<WorkingState>(run.WorkingStateJson);
            var receipts = AgentJson.Deserialize<List<ToolReceipt>>(run.ToolReceiptsJson);

            var result = await mutate(run, state, receipts);

            run.WorkingStateJson = AgentJson.Serialize(state);
            run.ToolReceiptsJson = AgentJson.Serialize(receipts);
            run.Revision++;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return result;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxUpdateAttempts)
            {
                // Another tool call of the same run committed first; reload and reapply.
            }
        }
    }

    public async Task MarkFailedAsync(Guid runId, CancellationToken cancellationToken)
    {
        await db.AgentRuns
            .Where(run => run.RunId == runId && run.Status == AgentRunStatus.Active)
            .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.Status, AgentRunStatus.Failed), cancellationToken);
    }
}
