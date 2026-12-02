using System.Runtime.CompilerServices;
using Ai.Application.Interfaces;
using Ai.Application.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ai.Application.Services;

/// <summary>
/// Runs replies one at a time per chat, under <see cref="IConversationRunLease"/>, and turns a stop request into cancellation of the reply.
/// Every entry point that can make the model or a tool do something in a chat goes through <see cref="TryStartAsync"/>.
/// </summary>
public sealed class ChatRunGate(IConversationRunLease lease, TimeProvider? clock = null, ILogger<ChatRunGate>? logger = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ILogger<ChatRunGate> _logger = logger ?? NullLogger<ChatRunGate>.Instance;

    /// <summary>How long a new message waits for the reply it interrupts to stop.</summary>
    public TimeSpan InterruptWait { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often a waiting message tries the lease again.</summary>
    public TimeSpan AcquireRetryInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How often a running reply checks for a stop and refreshes its hold; well inside <see cref="ConversationRunLeaseTimings.StaleAfter"/>.</summary>
    public TimeSpan WatchInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Starts a run in <paramref name="chatId"/>, or returns null when another one holds it. With <paramref name="interrupt"/>, the other run is
    /// asked to stop first, and this waits up to <see cref="InterruptWait"/> for it to let go.
    /// </summary>
    public async Task<ChatRun?> TryStartAsync(Guid chatId, bool interrupt, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        if (await lease.TryAcquireAsync(chatId, runId, cancellationToken))
        {
            return Start(chatId, runId, cancellationToken);
        }

        if (!interrupt)
        {
            _logger.LogWarning("[{ClassName}] Chat {ConversationId} already has a reply running", nameof(ChatRunGate), chatId);
            return null;
        }

        _logger.LogInformation("[{ClassName}] Interrupting the reply running in chat {ConversationId}", nameof(ChatRunGate), chatId);
        await lease.RequestStopAsync(chatId, cancellationToken);
        var deadline = _clock.GetUtcNow() + InterruptWait;
        while (_clock.GetUtcNow() < deadline)
        {
            await Task.Delay(AcquireRetryInterval, _clock, cancellationToken);
            if (await lease.TryAcquireAsync(chatId, runId, cancellationToken))
            {
                return Start(chatId, runId, cancellationToken);
            }
        }

        _logger.LogWarning("[{ClassName}] The reply in chat {ConversationId} did not stop within {Wait}", nameof(ChatRunGate), chatId, InterruptWait);
        return null;
    }

    /// <summary>Asks whatever runs in the chat to stop. False when nothing is running.</summary>
    public Task<bool> RequestStopAsync(Guid chatId, CancellationToken cancellationToken) => lease.RequestStopAsync(chatId, cancellationToken);

    private ChatRun Start(Guid chatId, Guid runId, CancellationToken requestToken)
    {
        _logger.LogDebug("[{ClassName}] Run {RunId} holds chat {ConversationId}", nameof(ChatRunGate), runId, chatId);
        return new ChatRun(lease, _clock, _logger, chatId, runId, WatchInterval, requestToken);
    }
}

/// <summary>
/// One reply holding a chat. <see cref="Token"/> is cancelled by a stop or by the client going away. Dispose it (always) to let the chat go.
/// </summary>
public sealed class ChatRun : IAsyncDisposable
{
    private readonly IConversationRunLease _lease;
    private readonly ILogger _logger;
    private readonly Guid _runId;
    private readonly CancellationToken _requestToken;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _linked;
    private readonly CancellationTokenSource _watching = new();
    private readonly Task _watcher;

    internal ChatRun(IConversationRunLease lease, TimeProvider clock, ILogger logger, Guid chatId, Guid runId, TimeSpan watchInterval, CancellationToken requestToken)
    {
        _lease = lease;
        _logger = logger;
        ChatId = chatId;
        _runId = runId;
        _requestToken = requestToken;
        _linked = CancellationTokenSource.CreateLinkedTokenSource(requestToken, _stop.Token);
        _watcher = WatchAsync(clock, watchInterval);
    }

    public Guid ChatId { get; }

    public CancellationToken Token => _linked.Token;

    /// <summary>Stopped on request, with the client still listening - so it should be told.</summary>
    public bool StoppedOnRequest => _stop.IsCancellationRequested && !_requestToken.IsCancellationRequested;

    /// <summary>
    /// Passes <paramref name="events"/> through, and ends them with <see cref="AiChatStopped"/> when the run was stopped, including when the
    /// stop surfaced as cancellation part-way through. Cancellation by the client going away is rethrown as usual.
    /// </summary>
    public async IAsyncEnumerable<AiChatEvent> StreamAsync(IAsyncEnumerable<AiChatEvent> events)
    {
        await using (var enumerator = events.GetAsyncEnumerator())
        {
            while (await MoveNextAsync(enumerator))
            {
                yield return enumerator.Current;
            }
        }

        if (StoppedOnRequest)
        {
            _logger.LogInformation("[{ClassName}] Chat {ConversationId} reply stopped on request", nameof(ChatRun), ChatId);
            yield return new AiChatStopped(ChatId);
        }
    }

    private async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<AiChatEvent> enumerator)
    {
        try
        {
            return await enumerator.MoveNextAsync();
        }
        catch (Exception ex) when (StoppedOnRequest)
        {
            // A cancelled request can surface as an I/O error from the model client as well as an OperationCanceledException.
            _logger.LogDebug(ex, "[{ClassName}] Chat {ConversationId} reply ended by its stop", nameof(ChatRun), ChatId);
            return false;
        }
    }

    private async Task WatchAsync(TimeProvider clock, TimeSpan interval)
    {
        try
        {
            while (!_watching.IsCancellationRequested)
            {
                await Task.Delay(interval, clock, _watching.Token);
                if (!await _lease.HeartbeatAsync(ChatId, _runId, _watching.Token))
                {
                    _logger.LogInformation("[{ClassName}] Run {RunId} in chat {ConversationId} was asked to stop", nameof(ChatRun), _runId, ChatId);
                    await _stop.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_watching.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A watcher that cannot reach the database lets the reply finish; the lease simply goes stale and can be taken over.
            _logger.LogWarning(ex, "[{ClassName}] Run {RunId} in chat {ConversationId} stopped watching for a stop", nameof(ChatRun), _runId, ChatId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _watching.CancelAsync();
        await _watcher;
        try
        {
            await _lease.ReleaseAsync(ChatId, _runId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{ClassName}] Run {RunId} could not let chat {ConversationId} go; it frees itself once stale", nameof(ChatRun), _runId, ChatId);
        }

        _linked.Dispose();
        _stop.Dispose();
        _watching.Dispose();
    }
}
