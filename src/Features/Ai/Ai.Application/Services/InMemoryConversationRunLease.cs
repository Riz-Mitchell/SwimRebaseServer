using Ai.Application.Interfaces;

namespace Ai.Application.Services;

/// <summary>A lease for one process only: the default when no database-backed one is given (tests, tools). Never use it with more than one instance.</summary>
public sealed class InMemoryConversationRunLease(TimeProvider? clock = null) : IConversationRunLease
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<Guid, (Guid RunId, DateTimeOffset HeartbeatAt, bool StopRequested)> _runs = new();
    private readonly Lock _gate = new();

    public Task<bool> TryAcquireAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_runs.TryGetValue(conversationId, out var held) && now - held.HeartbeatAt < ConversationRunLeaseTimings.StaleAfter)
            {
                return Task.FromResult(false);
            }

            _runs[conversationId] = (runId, now, false);
            return Task.FromResult(true);
        }
    }

    public Task<bool> RequestStopAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(conversationId, out var held))
            {
                return Task.FromResult(false);
            }

            _runs[conversationId] = held with { StopRequested = true };
            return Task.FromResult(true);
        }
    }

    public Task<bool> HeartbeatAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(conversationId, out var held) || held.RunId != runId || held.StopRequested)
            {
                return Task.FromResult(false);
            }

            _runs[conversationId] = held with { HeartbeatAt = _clock.GetUtcNow() };
            return Task.FromResult(true);
        }
    }

    public Task ReleaseAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_runs.TryGetValue(conversationId, out var held) && held.RunId == runId)
            {
                _runs.Remove(conversationId);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Whether a run holds the chat - for tests.</summary>
    public bool IsHeld(Guid conversationId)
    {
        lock (_gate)
        {
            return _runs.ContainsKey(conversationId);
        }
    }
}
