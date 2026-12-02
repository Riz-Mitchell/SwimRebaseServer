namespace Ai.Application.Interfaces;

/// <summary>
/// Lets only one reply run in a chat at a time, and lets anyone ask that reply to stop. It is held in the database, not in memory, because a
/// stop (or a new message) can reach a different server instance from the one running the reply. Every call commits at once, on its own
/// connection, so it is safe beside a run's own unit of work and from a background watcher.
/// </summary>
public interface IConversationRunLease
{
    /// <summary>
    /// Takes the chat for <paramref name="runId"/> when no run holds it, or the run holding it has stopped refreshing it for
    /// <see cref="ConversationRunLeaseTimings.StaleAfter"/> (its instance died). Clears any earlier stop request.
    /// </summary>
    Task<bool> TryAcquireAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken);

    /// <summary>Asks the run holding the chat to stop. False when nothing is running.</summary>
    Task<bool> RequestStopAsync(Guid conversationId, CancellationToken cancellationToken);

    /// <summary>Refreshes the run's hold on the chat. False when it should stop: a stop was asked for, or another run took the chat over.</summary>
    Task<bool> HeartbeatAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken);

    /// <summary>Lets the chat go, if <paramref name="runId"/> still holds it.</summary>
    Task ReleaseAsync(Guid conversationId, Guid runId, CancellationToken cancellationToken);
}

public static class ConversationRunLeaseTimings
{
    /// <summary>A run whose heartbeat is older than this is treated as dead.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);
}
