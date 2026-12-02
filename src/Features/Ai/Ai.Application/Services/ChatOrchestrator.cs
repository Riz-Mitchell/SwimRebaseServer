using System.Runtime.CompilerServices;
using Ai.Application.Exceptions;
using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shared.Application;

namespace Ai.Application.Services;

/// <summary>
/// Entry points for the Ai chat feature. All of them feed the same <see cref="ConversationRunner"/>:
/// <see cref="SendUserMessageAsync"/> starts a normal turn, <see cref="ResolveToolApprovalAsync"/>
/// resumes one after a gated (write/destructive) tool call was approved or denied,
/// <see cref="AnswerQuestionAsync"/> after a question was answered, and <see cref="CancelSubAgentAsync"/>
/// after the user abandoned a running sub-agent.
/// </summary>
public sealed class ChatOrchestrator(
    IConversationRepository conversations,
    IToolExecutionRepository toolExecutions,
    IUploadedImageRepository uploadedImages,
    [FromKeyedServices(AiKeys.UnitOfWork)] IUnitOfWork unitOfWork,
    IChatCompactionService compaction,
    IAiUserProvisioningService aiUserProvisioning,
    GatedToolApprovalResolver approvalResolver,
    ConversationRunner runner,
    IAiToolRegistry toolRegistry,
    IEventTracker eventTracker,
    IConversationTitler titler,
    ITokenUsageRepository tokenUsage,
    ILogger<ChatOrchestrator>? logger = null,
    ChatRunGate? runGate = null)
{
    private readonly ILogger<ChatOrchestrator> _logger = logger ?? NullLogger<ChatOrchestrator>.Instance;
    private readonly ChatRunGate _runGate = runGate ?? new ChatRunGate(new InMemoryConversationRunLease());

    public const string StillFinishingError = "The last reply is still finishing - try again in a moment.";

    public const string BusyError = "A reply is still running in this chat - wait for it to finish, or stop it.";

    /// <summary>What a declined approval tells the model when the user sends a new message instead of deciding.</summary>
    public const string MovedOnReason = "The user sent a new message instead of answering.";

    public async IAsyncEnumerable<AiChatEvent> SendUserMessageAsync(
        Guid userId,
        Guid? conversationId,
        string userMessage,
        IReadOnlyList<Guid>? imageIds,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool autoSave = false,
        Guid? clientMessageId = null)
    {
        // The one point of contact: every other Ai entity FKs to AiUser, so it must exist before
        // GetOrCreateConversationAsync (or anything downstream) can insert a row that references it.
        await aiUserProvisioning.EnsureExistsAsync(userId, cancellationToken);

        // Before anything is created, so resending a chat's first message does not start a second chat.
        var messageKey = clientMessageId == Guid.Empty ? null : clientMessageId;
        if (messageKey is { } key && await conversations.FindClientMessageAsync(userId, key, cancellationToken) is { } seen)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} sent client message {ClientMessageId} again; not running it twice", nameof(ChatOrchestrator), userId, key);
            yield return new AiChatDuplicateMessage(seen.ConversationId);
            yield break;
        }

        var (conversation, created) = await GetOrCreateConversationAsync(userId, conversationId, userMessage, cancellationToken);
        var firstTitle = conversation.Title;
        _logger.LogInformation("[{ClassName}] User {UserId} sent a message to {Outcome} conversation {ConversationId} ({ImageCount} image(s))",
            nameof(ChatOrchestrator), userId, created ? "new" : "existing", conversation.Id, imageIds?.Count ?? 0);
        if (conversation.IsArchived)
        {
            _logger.LogWarning("[{ClassName}] Rejected message to archived conversation {ConversationId}", nameof(ChatOrchestrator), conversation.Id);
            yield return new AiChatError("This conversation is archived - unarchive it before sending new messages.");
            yield break;
        }

        if (conversation.Kind != ConversationKinds.Chat)
        {
            _logger.LogWarning("[{ClassName}] Rejected direct message to {Kind} conversation {ConversationId}", nameof(ChatOrchestrator), conversation.Kind, conversation.Id);
            yield return new AiChatError("This conversation belongs to a sub-agent and cannot be messaged directly.");
            yield break;
        }

        List<ImageContentBlock>? imageBlocks = null;
        if (imageIds is { Count: > 0 })
        {
            imageBlocks = new List<ImageContentBlock>(imageIds.Count);
            foreach (var imageId in imageIds)
            {
                var image = await uploadedImages.FindAsync(userId, imageId, cancellationToken);
                if (image is null || image.Status != UploadedImageStatus.Confirmed)
                {
                    _logger.LogWarning("[{ClassName}] User {UserId} attached image {ImageId}, which is not a confirmed upload", nameof(ChatOrchestrator), userId, imageId);
                    yield return new AiChatError($"Image '{imageId}' is not a confirmed upload for this account.");
                    yield break;
                }

                image.UsedAt = DateTimeOffset.UtcNow;
                imageBlocks.Add(new ImageContentBlock(image.ObjectKey, image.ContentType, image.Id));
            }
        }

        // A new message interrupts the reply running in this chat, if there is one: it is asked to stop, and this waits for it to let go.
        var run = await _runGate.TryStartAsync(conversation.Id, interrupt: true, cancellationToken);
        if (run is null)
        {
            yield return new AiChatError(StillFinishingError);
            yield break;
        }

        await using (run)
        {
            await foreach (var chatEvent in run.StreamAsync(SendInRunAsync(
                userId, conversation, created, firstTitle, userMessage, imageBlocks, autoSave, messageKey, run.Token, cancellationToken)))
            {
                yield return chatEvent;
            }
        }
    }

    /// <summary>The part of sending that changes the chat, run while holding it. <paramref name="runToken"/> ends with a stop; the title uses <paramref name="requestToken"/>.</summary>
    private async IAsyncEnumerable<AiChatEvent> SendInRunAsync(
        Guid userId, Conversation conversation, bool created, string? firstTitle, string userMessage, List<ImageContentBlock>? imageBlocks,
        bool autoSave, Guid? messageKey, CancellationToken runToken, CancellationToken requestToken)
    {
        // Anything still waiting on the user from the last reply is settled first: the model API rejects history with a tool call and no
        // result, so a message on top of one would block the chat for good. Approvals are declined and questions left unanswered, since
        // the user has moved on; a sub-agent still waiting on the user has to be answered or cancelled.
        var blocked = false;
        await foreach (var chatEvent in DeclineOutstandingAsync(userId, conversation.Id, () => blocked = true, runToken))
        {
            yield return chatEvent;
        }

        if (blocked)
        {
            yield break;
        }

        await CloseInterruptedTurnAsync(conversation.Id, runToken);

        var sequenceNumber = await conversations.GetNextSequenceNumberAsync(conversation.Id, runToken);
        conversations.AddMessage(ConversationMessageFactory.CreateUserMessage(conversation.Id, sequenceNumber, userMessage, imageBlocks));
        conversation.LastMessageAt = DateTimeOffset.UtcNow;
        conversation.AutoSave = autoSave;
        if (messageKey is { } newKey)
        {
            conversations.AddClientMessage(new AiClientMessage
            {
                UserId = userId, ClientMessageId = newKey, ConversationId = conversation.Id, CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        AiClientMessage? savedFirst = null;
        try
        {
            await unitOfWork.SaveChangesAsync(runToken);
        }
        catch (Exception ex) when (messageKey is not null && ex is not OperationCanceledException)
        {
            // Two copies at once: the key lets only one be saved. Anything else that failed the save is a real error.
            savedFirst = await conversations.FindClientMessageAsync(userId, messageKey.Value, runToken);
            if (savedFirst is null)
            {
                throw;
            }
        }

        if (savedFirst is not null)
        {
            yield return new AiChatDuplicateMessage(savedFirst.ConversationId);
            yield break;
        }

        await eventTracker.TrackAsync(userId, EventTypes.AiMessageSent, null, runToken);
        _logger.LogInformation("[{ClassName}] Stored message {SequenceNumber} in conversation {ConversationId}; starting the turn", nameof(ChatOrchestrator), sequenceNumber, conversation.Id);

        await compaction.CompactIfNeededAsync(conversation.Id, userId, runToken);

        // A new chat is named by a cheap model while the first reply streams; the title cut from the message stays until then. The call
        // does no database work, so it is safe beside the turn, and the result is saved here, between events, on this one flow. It is not
        // stopped with the reply: the chat still needs a name.
        var titleTask = created ? StartTitle(userMessage, imageBlocks is { Count: > 0 }, requestToken) : null;

        await foreach (var chatEvent in runner.RunAsync(userId, conversation.Id, runToken))
        {
            if (titleTask is not null && chatEvent is AiChatCompleted or AiChatError)
            {
                var titled = await ApplyTitleAsync(userId, conversation, firstTitle, titleTask, requestToken);
                titleTask = null;
                if (titled is not null)
                {
                    yield return titled;
                }
            }

            yield return chatEvent;
        }

        // The stream ended some other way (a turn that stopped for a question or an approval, or a stop): the title still goes out, as the last event.
        if (titleTask is not null && await ApplyTitleAsync(userId, conversation, firstTitle, titleTask, requestToken) is { } late)
        {
            yield return late;
        }
    }

    /// <summary>
    /// Settles what the last reply left waiting on the user, because they sent a new message instead: approvals are declined and questions
    /// left unanswered, without resuming the model. A sub-agent that is waiting on the user blocks the message (<paramref name="block"/>);
    /// one waiting on nothing (it was stopped or cut off as it started) is cancelled, since nothing else could ever finish it.
    /// </summary>
    private async IAsyncEnumerable<AiChatEvent> DeclineOutstandingAsync(
        Guid userId, Guid conversationId, Action block, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var outstanding = await toolExecutions.GetPendingForConversationAsync(userId, conversationId, cancellationToken);
        if (outstanding.Count == 0)
        {
            yield break;
        }

        foreach (var subAgent in outstanding.Where(r => r.ConversationId == conversationId && r.Status == ToolExecutionStatus.InProgress))
        {
            var child = await conversations.FindChildAsync(userId, subAgent.Id, cancellationToken);
            if (child is not null && outstanding.Any(r => r.ConversationId == child.Id))
            {
                _logger.LogWarning("[{ClassName}] Rejected message to conversation {ConversationId}: sub-agent {RequestId} is waiting on the user", nameof(ChatOrchestrator), conversationId, subAgent.Id);
                yield return new AiChatError("This conversation has a sub-agent waiting on you - answer it or cancel it before sending a new message.");
                block();
                yield break;
            }
        }

        foreach (var subAgent in outstanding.Where(r => r.ConversationId == conversationId && r.Status == ToolExecutionStatus.InProgress))
        {
            if (await toolExecutions.FindAsync(userId, subAgent.Id, cancellationToken) is not { } tracked)
            {
                continue;
            }

            _logger.LogWarning("[{ClassName}] Sub-agent {RequestId} in conversation {ConversationId} was waiting on nothing; cancelling it", nameof(ChatOrchestrator), subAgent.Id, conversationId);
            await foreach (var chatEvent in approvalResolver.CancelSubAgentAsync(userId, tracked, new ToolApprovalResolution(), cancellationToken))
            {
                yield return chatEvent;
            }
        }

        var waiting = new List<ToolExecutionRequest>();
        foreach (var pending in outstanding.Where(r => r.ConversationId == conversationId && r.Status == ToolExecutionStatus.PendingApproval))
        {
            if (await toolExecutions.FindAsync(userId, pending.Id, cancellationToken) is { Status: ToolExecutionStatus.PendingApproval } tracked)
            {
                waiting.Add(tracked);
            }
        }

        if (waiting.Count == 0)
        {
            yield break;
        }

        _logger.LogInformation("[{ClassName}] User {UserId} moved on in conversation {ConversationId}; declining {Count} waiting request(s)",
            nameof(ChatOrchestrator), userId, conversationId, waiting.Count);
        await foreach (var chatEvent in approvalResolver.DeclineAsync(userId, waiting, MovedOnReason, cancellationToken))
        {
            yield return chatEvent;
        }
    }

    public const string InterruptedToolResult =
        "This call was interrupted, so it may or may not have taken effect. Check what is saved before trying it again.";

    /// <summary>
    /// A turn cut off between a tool call and its result (a crash) leaves history the model API rejects for good. With nothing waiting on the
    /// user, such calls are given a result saying so. Only called while holding the chat, so no reply can still be about to write that result.
    /// </summary>
    private async Task CloseInterruptedTurnAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var live = await conversations.GetLiveContextMessagesAsync(conversationId, cancellationToken);
        if (live.Count == 0 || live[^1] is not { Role: MessageRole.Assistant } last)
        {
            return;
        }

        var calls = ChatContentJson.Deserialize(last.RawContentJson).OfType<ToolUseContentBlock>().ToList();
        if (calls.Count == 0)
        {
            return;
        }

        var sequence = await conversations.GetNextSequenceNumberAsync(conversationId, cancellationToken);
        conversations.AddMessage(ConversationMessageFactory.CreateUnfinishedToolResultMessage(
            conversationId, sequence, calls.Select(c => (c.Id, c.ToolName)), toolRegistry, InterruptedToolResult));
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogWarning("[{ClassName}] Closed an interrupted turn in conversation {ConversationId} ({Calls} call(s) had no result)",
            nameof(ChatOrchestrator), conversationId, calls.Count);
    }

    private Task<TitleResult> StartTitle(string userMessage, bool hasImages, CancellationToken cancellationToken)
    {
        try
        {
            return titler.GenerateAsync(userMessage, hasImages, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{ClassName}] Chat title could not be started", nameof(ChatOrchestrator));
            return Task.FromResult(TitleResult.None);
        }
    }

    /// <summary>Saves the generated title unless the chat has been renamed meanwhile; null when there is nothing to announce.</summary>
    private async Task<AiChatTitleUpdated?> ApplyTitleAsync(
        Guid userId, Conversation conversation, string? firstTitle, Task<TitleResult> titleTask, CancellationToken cancellationToken)
    {
        try
        {
            var result = await titleTask;
            if (result.Usage is { } usage)
            {
                tokenUsage.Add(ConversationMessageFactory.CreateUsageRecord(userId, conversation.Id, usage));
            }

            var announce = result.Title is { } title && conversation.Title == firstTitle && title != firstTitle;
            if (announce)
            {
                conversation.Title = result.Title;
            }

            if (announce || result.Usage is not null)
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }

            if (announce)
            {
                _logger.LogInformation("[{ClassName}] Titled conversation {ConversationId} '{Title}'", nameof(ChatOrchestrator), conversation.Id, result.Title);
            }

            return announce ? new AiChatTitleUpdated(conversation.Id, result.Title!) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never let naming a chat break the chat.
            _logger.LogWarning(ex, "[{ClassName}] Conversation {ConversationId} could not be given a generated title", nameof(ChatOrchestrator), conversation.Id);
            return null;
        }
    }

    public IAsyncEnumerable<AiChatEvent> ResolveToolApprovalAsync(
        Guid userId, Guid toolExecutionRequestId, bool approve, string? denialReason, CancellationToken cancellationToken) =>
        InRunForRequestAsync(userId, toolExecutionRequestId, token => ResolveToolApprovalInRunAsync(userId, toolExecutionRequestId, approve, denialReason, token), cancellationToken);

    public IAsyncEnumerable<AiChatEvent> AnswerQuestionAsync(
        Guid userId, Guid toolExecutionRequestId, IReadOnlyList<string> answers, CancellationToken cancellationToken) =>
        InRunForRequestAsync(userId, toolExecutionRequestId, token => AnswerQuestionInRunAsync(userId, toolExecutionRequestId, answers, token), cancellationToken);

    /// <summary>The user abandoned a running sub-agent (e.g. walked away from an interview): settles its tool call as declined so the chat is unblocked.</summary>
    public IAsyncEnumerable<AiChatEvent> CancelSubAgentAsync(Guid userId, Guid toolExecutionRequestId, CancellationToken cancellationToken) =>
        InRunForRequestAsync(userId, toolExecutionRequestId, token => CancelSubAgentInRunAsync(userId, toolExecutionRequestId, token), cancellationToken);

    /// <summary>
    /// Runs <paramref name="body"/> while holding the chat the request belongs to. Unlike a new message, a decision on a request does not
    /// interrupt a running reply: it is refused, since the reply it would resume may be the one running.
    /// </summary>
    private async IAsyncEnumerable<AiChatEvent> InRunForRequestAsync(
        Guid userId, Guid toolExecutionRequestId, Func<CancellationToken, IAsyncEnumerable<AiChatEvent>> body,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = await toolExecutions.FindAsync(userId, toolExecutionRequestId, cancellationToken);
        var chatId = request is null ? null : await conversations.FindRootChatIdAsync(userId, request.ConversationId, cancellationToken);
        if (chatId is null)
        {
            // Nothing to hold: the body reports the missing request.
            await foreach (var chatEvent in body(cancellationToken))
            {
                yield return chatEvent;
            }

            yield break;
        }

        var run = await _runGate.TryStartAsync(chatId.Value, interrupt: false, cancellationToken);
        if (run is null)
        {
            yield return new AiChatError(BusyError);
            yield break;
        }

        await using (run)
        {
            await foreach (var chatEvent in run.StreamAsync(body(run.Token)))
            {
                yield return chatEvent;
            }
        }
    }

    private async IAsyncEnumerable<AiChatEvent> ResolveToolApprovalInRunAsync(
        Guid userId,
        Guid toolExecutionRequestId,
        bool approve,
        string? denialReason,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = await toolExecutions.FindAsync(userId, toolExecutionRequestId, cancellationToken);
        if (request is null || request.Status != ToolExecutionStatus.PendingApproval)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} tried to {Decision} tool request {ToolRequestId}, which is not pending approval (status {Status})",
                nameof(ChatOrchestrator), userId, approve ? "approve" : "deny", toolExecutionRequestId, request?.Status);
            yield return new AiChatError("This request is no longer pending approval.");
            yield break;
        }

        _logger.LogInformation("[{ClassName}] User {UserId} {Decision} tool request {ToolRequestId} ({ToolName})",
            nameof(ChatOrchestrator), userId, approve ? "approved" : "denied", toolExecutionRequestId, request.ToolName);
        var interaction = toolRegistry.Find(request.ToolName)?.Interaction;
        if (interaction == ToolInteractionKind.Question)
        {
            _logger.LogWarning("[{ClassName}] Tool request {ToolRequestId} is a question and cannot be approved or denied", nameof(ChatOrchestrator), toolExecutionRequestId);
            yield return new AiChatError("This request is a question - resolve it via the answer endpoint, not approve/deny.");
            yield break;
        }

        if (interaction == ToolInteractionKind.SubAgent)
        {
            _logger.LogWarning("[{ClassName}] Tool request {ToolRequestId} is a running sub-agent and cannot be approved or denied", nameof(ChatOrchestrator), toolExecutionRequestId);
            yield return new AiChatError("This request is a running sub-agent - answer its questions, or cancel it via the cancel endpoint.");
            yield break;
        }

        var resolution = new ToolApprovalResolution();
        await foreach (var chatEvent in approvalResolver.ResolveAsync(userId, request, approve, denialReason, resolution, cancellationToken))
        {
            yield return chatEvent;
        }

        if (resolution.ReadyConversationId is not { } readyConversationId)
        {
            _logger.LogInformation("[{ClassName}] Tool request {ToolRequestId} resolved; sibling requests are still pending so the turn stays paused", nameof(ChatOrchestrator), toolExecutionRequestId);
            yield return new AiChatPermissionResolved(request.ConversationId, request.Id, approve);
            yield break;
        }

        await foreach (var chatEvent in runner.RunAsync(userId, readyConversationId, cancellationToken))
        {
            yield return chatEvent;
        }
    }

    private async IAsyncEnumerable<AiChatEvent> AnswerQuestionInRunAsync(
        Guid userId,
        Guid toolExecutionRequestId,
        IReadOnlyList<string> answers,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = await toolExecutions.FindAsync(userId, toolExecutionRequestId, cancellationToken);
        if (request is null || request.Status != ToolExecutionStatus.PendingApproval)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} tried to answer tool request {ToolRequestId}, which is not pending (status {Status})",
                nameof(ChatOrchestrator), userId, toolExecutionRequestId, request?.Status);
            yield return new AiChatError("This request is no longer pending approval.");
            yield break;
        }

        if (toolRegistry.Find(request.ToolName)?.Interaction != ToolInteractionKind.Question)
        {
            _logger.LogWarning("[{ClassName}] Tool request {ToolRequestId} ({ToolName}) is not a question and cannot be answered", nameof(ChatOrchestrator), toolExecutionRequestId, request.ToolName);
            yield return new AiChatError("This request is not a question - resolve it via approve/deny, not the answer endpoint.");
            yield break;
        }

        _logger.LogInformation("[{ClassName}] User {UserId} answered tool request {ToolRequestId} ({ToolName}) with {AnswerCount} answer(s)",
            nameof(ChatOrchestrator), userId, toolExecutionRequestId, request.ToolName, answers.Count);
        var resolution = new ToolApprovalResolution();
        await foreach (var chatEvent in approvalResolver.AnswerAsync(userId, request, answers, resolution, cancellationToken))
        {
            yield return chatEvent;
        }

        if (resolution.ReadyConversationId is not { } readyConversationId)
        {
            _logger.LogInformation("[{ClassName}] Question {ToolRequestId} answered; sibling requests are still pending so the turn stays paused", nameof(ChatOrchestrator), toolExecutionRequestId);
            yield break;
        }

        await foreach (var chatEvent in runner.RunAsync(userId, readyConversationId, cancellationToken))
        {
            yield return chatEvent;
        }
    }

    private async IAsyncEnumerable<AiChatEvent> CancelSubAgentInRunAsync(
        Guid userId,
        Guid toolExecutionRequestId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = await toolExecutions.FindAsync(userId, toolExecutionRequestId, cancellationToken);
        if (request is null || request.Status != ToolExecutionStatus.InProgress
            || toolRegistry.Find(request.ToolName)?.Interaction != ToolInteractionKind.SubAgent)
        {
            _logger.LogWarning("[{ClassName}] User {UserId} tried to cancel tool request {ToolRequestId}, which is not a running sub-agent (status {Status})",
                nameof(ChatOrchestrator), userId, toolExecutionRequestId, request?.Status);
            yield return new AiChatError("This request is not a running sub-agent.");
            yield break;
        }

        _logger.LogInformation("[{ClassName}] User {UserId} cancelled sub-agent tool request {ToolRequestId} ({ToolName})", nameof(ChatOrchestrator), userId, toolExecutionRequestId, request.ToolName);

        var resolution = new ToolApprovalResolution();
        await foreach (var chatEvent in approvalResolver.CancelSubAgentAsync(userId, request, resolution, cancellationToken))
        {
            yield return chatEvent;
        }

        if (resolution.ReadyConversationId is not { } readyConversationId)
        {
            yield break;
        }

        await foreach (var chatEvent in runner.RunAsync(userId, readyConversationId, cancellationToken))
        {
            yield return chatEvent;
        }
    }

    private async Task<(Conversation Conversation, bool Created)> GetOrCreateConversationAsync(
        Guid userId, Guid? conversationId, string initialMessage, CancellationToken cancellationToken)
    {
        if (conversationId is { } id)
        {
            var existing = await conversations.FindAsync(userId, id, cancellationToken);
            if (existing is null)
            {
                _logger.LogWarning("[{ClassName}] User {UserId} tried to use conversation {ConversationId}, which does not exist for them", nameof(ChatOrchestrator), userId, id);
                throw new ConversationAccessDeniedException(id);
            }

            return (existing, false);
        }

        var conversation = new Conversation
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Title = ConversationTitleGenerator.Generate(initialMessage),
            CreatedAt = DateTimeOffset.UtcNow,
            LastMessageAt = DateTimeOffset.UtcNow,
        };

        conversations.Add(conversation);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("[{ClassName}] Created conversation {ConversationId} for user {UserId}", nameof(ChatOrchestrator), conversation.Id, userId);
        return (conversation, true);
    }
}
