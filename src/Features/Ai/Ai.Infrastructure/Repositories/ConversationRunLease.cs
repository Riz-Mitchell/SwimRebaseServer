using Ai.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ai.Infrastructure.Repositories;

/// <summary>
/// <see cref="IConversationRunLease"/> on the conversations table. Each call is one conditional UPDATE in a scope of its own, so it commits at once
/// and never shares a DbContext with the run it guards (the watcher calls it while the run is using its own context).
/// </summary>
public sealed class ConversationRunLease(IServiceScopeFactory scopes, TimeProvider clock) : IConversationRunLease
{
    public async Task<bool> TryAcquireAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var staleBefore = now - ConversationRunLeaseTimings.StaleAfter;
        return await UpdateAsync(db => db.Conversations
            .Where(c => c.Id == conversationId && (c.ActiveRunId == null || c.ActiveRunHeartbeatAt == null || c.ActiveRunHeartbeatAt < staleBefore))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.ActiveRunId, runId)
                .SetProperty(c => c.ActiveRunHeartbeatAt, now)
                .SetProperty(c => c.StopRequestedAt, (DateTimeOffset?)null), cancellationToken)) == 1;
    }

    public async Task<bool> RequestStopAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return await UpdateAsync(db => db.Conversations
            .Where(c => c.Id == conversationId && c.ActiveRunId != null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.StopRequestedAt, now), cancellationToken)) == 1;
    }

    public async Task<bool> HeartbeatAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return await UpdateAsync(db => db.Conversations
            .Where(c => c.Id == conversationId && c.ActiveRunId == runId && c.StopRequestedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.ActiveRunHeartbeatAt, now), cancellationToken)) == 1;
    }

    public Task ReleaseAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken) =>
        UpdateAsync(db => db.Conversations
            .Where(c => c.Id == conversationId && c.ActiveRunId == runId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.ActiveRunId, (Guid?)null)
                .SetProperty(c => c.ActiveRunHeartbeatAt, (DateTimeOffset?)null)
                .SetProperty(c => c.StopRequestedAt, (DateTimeOffset?)null), cancellationToken));

    private async Task<int> UpdateAsync(Func<AiDbContext, Task<int>> update)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await update(scope.ServiceProvider.GetRequiredService<AiDbContext>());
    }
}
