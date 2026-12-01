using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shared.Application;

namespace Ai.Application.Services;

/// <summary>
/// The core model loop: stream one turn, persist it, then either auto-execute read tools and loop
/// again, pause on gated calls (approval, a question, or a sub-agent - one request row per call), or
/// finish. What differs between the main chat and a sub-agent's conversation - system prompt, tool set,
/// loop policies - comes from the conversation's <see cref="AgentProfile"/>.
/// <see cref="ConversationRunner"/> is the entry point that chains loops together (parent, child, parent again).
/// </summary>
public sealed class ChatTurnLoop(
    IConversationRepository conversations,
    IToolExecutionRepository toolExecutions,
    ITokenUsageRepository tokenUsage,
    [FromKeyedServices(AiKeys.UnitOfWork)] IUnitOfWork unitOfWork,
    IAiChatClient chatClient,
    IAiToolRegistry toolRegistry,
    IChatCompactionService compaction,
    ToolExecutor toolExecutor,
    ToolTurnCloser turnCloser,
    IAgentProfileProvider profiles,
    IEnumerable<IToolInteraction> interactions,
    ILogger<ChatTurnLoop> logger)
{
    private const int MaxLoopIterations = 8;

    public async IAsyncEnumerable<AiChatEvent> RunAsync(
        Guid userId, Guid conversationId, TurnLoopOutcome outcome, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var conversation = await conversations.FindAsync(userId, conversationId, cancellationToken);
        if (conversation is null)
        {
            logger.LogWarning("[{ClassName}] Conversation {ConversationId} not found for user {UserId}", nameof(ChatTurnLoop), conversationId, userId);
            yield return new AiChatError("Conversation not found.");
            yield break;
        }

        var profile = profiles.Get(conversation.Kind);
        outcome.ParentToolExecutionRequestId = conversation.ParentToolExecutionRequestId;

        // The same for every turn of every conversation of this kind: the tool list is the start of the prompt the provider caches,
        // so it must not depend on what the conversation holds (an attached image, say) or the cache is rewritten when that changes.
        var tools = toolRegistry.GetAll()
            .Where(profile.Includes)
            .Select(t => new AiToolSpec(t.Name, t.Description, t.JsonSchema, t.RequiresApproval))
            .ToList();
        var imageToolNames = toolRegistry.GetAll().Where(t => t.Requires == ToolRequirement.ImageAttachment).Select(t => t.Name).ToHashSet();
        var autoSavePolicy = new AutoSavePolicy();

        for (var iteration = 0; iteration < MaxLoopIterations; iteration++)
        {
            var summary = await conversations.GetLatestSummaryAsync(conversationId, cancellationToken);
            var liveMessages = await conversations.GetLiveContextMessagesAsync(conversationId, cancellationToken);
            var storedMessages = ChatContextMapper.ToChatMessages(liveMessages);
            var chatMessages = profile.Kind == ConversationKinds.Chat
                ? ChatContextMapper.ReplaceFinishedImages(storedMessages, imageToolNames)
                : storedMessages;

            var textBuffer = new StringBuilder();
            TurnCompletedEvent? completed = null;
            var faulted = false;

            yield return new AiChatTurnStarted(conversationId);

            var turnStartedAt = Stopwatch.GetTimestamp();

            await foreach (var evt in chatClient.StreamTurnAsync(
                new ChatTurnRequest(
                    chatMessages, BuildSystemPrompt(profile, summary), tools,
                    Model: profile.Model, MaxTokens: profile.MaxTokens,
                    PromptCaching: profile.PromptCaching, RequireToolUse: profile.RequireToolUse, Effort: profile.Effort),
                cancellationToken))
            {
                switch (evt)
                {
                    case TextDeltaEvent delta:
                        textBuffer.Append(delta.Text);
                        yield return new AiChatTextDelta(delta.Text);
                        break;
                    case TurnCompletedEvent tc:
                        completed = tc;
                        break;
                    case ErrorEvent err:
                        logger.LogError("[{ClassName}] Model stream failed for conversation {ConversationId}: {Message}", nameof(ChatTurnLoop), conversationId, err.Message);
                        yield return new AiChatError(err.Message);
                        faulted = true;
                        break;
                }
            }

            if (faulted)
            {
                yield break;
            }

            if (completed is null)
            {
                logger.LogError("[{ClassName}] Model stream for conversation {ConversationId} ended without a completion", nameof(ChatTurnLoop), conversationId);
                yield return new AiChatError("The model returned no completion.");
                yield break;
            }

            LogTurn(profile, conversationId, iteration, chatMessages, tools, completed, Stopwatch.GetElapsedTime(turnStartedAt));

            tokenUsage.Add(ConversationMessageFactory.CreateUsageRecord(userId, conversationId, completed.Usage));
            yield return new AiChatUsage(
                conversationId,
                completed.Usage.Model,
                completed.Usage.InputTokens,
                completed.Usage.OutputTokens,
                completed.Usage.CacheCreationInputTokens,
                completed.Usage.CacheReadInputTokens);

            var assistantSequence = await conversations.GetNextSequenceNumberAsync(conversationId, cancellationToken);
            var assistantMessage = ConversationMessageFactory.CreateAssistantMessage(
                conversationId, assistantSequence, textBuffer.ToString(), completed.AssistantRawContentJson);
            conversations.AddMessage(assistantMessage);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await conversations.TouchLastMessageAtAsync(conversationId, DateTimeOffset.UtcNow, cancellationToken);

            if (completed.ToolCalls.Count == 0)
            {
                if (profile.RequireToolUse)
                {
                    logger.LogWarning(
                        "[{ClassName}] {Kind} conversation {ConversationId} answered in prose although its profile requires a tool call (stop={StopReason}, {OutputTokens} output tokens)",
                        nameof(ChatTurnLoop), profile.Kind, conversationId, completed.StopReason, completed.Usage.OutputTokens);
                }

                outcome.EndedWithoutToolCall = true;
                yield return new AiChatCompleted(conversationId, assistantMessage.Id);
                yield break;
            }

            var autoSaved = conversation.AutoSave
                ? await ReserveAutoSavesAsync(userId, conversationId, completed.ToolCalls, autoSavePolicy, cancellationToken)
                : [];
            // A write made without approval cannot be taken back by dropping the connection, so its result must be stored whatever happens
            // to the client: nothing is streamed and nothing is cancellable between running it and saving. Otherwise the history would keep a
            // tool call with no result, and the conversation could not continue.
            var holdEvents = autoSaved.Count > 0;
            var turnToken = holdEvents ? CancellationToken.None : cancellationToken;
            var held = new List<AiChatEvent>();

            var gated = completed.ToolCalls.Where(c => c.RequiresApproval && !autoSaved.ContainsKey(c.ToolUseId)).ToList();
            if (gated.Count > 0)
            {
                logger.LogInformation("[{ClassName}] Conversation {ConversationId} raised {GatedCount} gated call(s): {Tools}",
                    nameof(ChatTurnLoop), conversationId, gated.Count, string.Join(",", gated.Select(c => c.ToolName)));
                // A turn can mix gated calls with plain (read-only) ones, and the model needs every tool_use in the turn answered
                // together. The plain ones are safe to run right now; record them as already-settled requests alongside the gated
                // ones so whichever call settles the turn last folds everyone's result into the one tool_result message.
                foreach (var call in completed.ToolCalls.Where(c => !gated.Contains(c)))
                {
                    var plainTool = toolRegistry.Find(call.ToolName);
                    var plainName = plainTool?.DisplayName ?? call.ToolName;
                    var plainEffect = plainTool?.Effect ?? ToolEffect.Neutral;
                    var plainStarted = new AiChatToolStarted(conversationId, call.ToolUseId, call.ToolName, plainName, plainEffect);
                    if (holdEvents) held.Add(plainStarted);
                    else yield return plainStarted;

                    var plainStartedAt = Stopwatch.GetTimestamp();
                    var plainSummary = await toolExecutor.ExecuteAsync(userId, conversationId, call.ToolUseId, call.ToolName, call.InputJson, turnToken);
                    LogToolResult(profile, conversationId, call, plainSummary, Stopwatch.GetElapsedTime(plainStartedAt));
                    Settle(conversationId, call, plainSummary, autoSaved, autoSavePolicy);
                    var settledRequest = ConversationMessageFactory.CreateToolExecutionRequest(conversationId, userId, assistantMessage.Id, call);
                    settledRequest.Status = plainSummary.Success ? ToolExecutionStatus.Executed : ToolExecutionStatus.Failed;
                    settledRequest.ResultJson = plainSummary.ResultJson;
                    settledRequest.AffectedCount = plainSummary.AffectedCount;
                    settledRequest.ResolvedAt = DateTimeOffset.UtcNow;
                    toolExecutions.Add(settledRequest);

                    var plainCompleted = new AiChatToolCompleted(
                        conversationId, call.ToolUseId, call.ToolName, plainName, plainEffect, plainSummary.Success, plainSummary.AffectedCount, plainSummary.Resources);
                    if (holdEvents) held.Add(plainCompleted);
                    else yield return plainCompleted;
                }

                var raised = new List<ToolExecutionRequest>();
                foreach (var call in gated)
                {
                    var request = ConversationMessageFactory.CreateToolExecutionRequest(conversationId, userId, assistantMessage.Id, call);
                    toolExecutions.Add(request);
                    raised.Add(request);

                    var tool = toolRegistry.Find(call.ToolName);
                    var interaction = interactions.First(i => i.Kind == (tool?.Interaction ?? ToolInteractionKind.Approval));
                    var events = await interaction.RaiseAsync(new ToolRaiseContext(userId, conversationId, call, request, tool, outcome), turnToken);
                    if (holdEvents)
                    {
                        held.AddRange(events);
                        continue;
                    }

                    foreach (var raisedEvent in events)
                    {
                        yield return raisedEvent;
                    }
                }

                await unitOfWork.SaveChangesAsync(turnToken);
                foreach (var heldEvent in held)
                {
                    yield return heldEvent;
                }

                if (raised.All(r => r.Status is not (ToolExecutionStatus.PendingApproval or ToolExecutionStatus.InProgress)))
                {
                    // Every gated call was settled as it was raised (e.g. a sub-agent that could not start), so there
                    // is nothing for the user to do - close the turn ourselves and let the model see the results.
                    logger.LogWarning("[{ClassName}] Every gated call in conversation {ConversationId} settled as it was raised; closing the turn without waiting on the user", nameof(ChatTurnLoop), conversationId);
                    var settled = new ToolApprovalResolution();
                    await foreach (var closeEvent in turnCloser.ResolveAsync(userId, raised[0], _ => { }, settled, cancellationToken))
                    {
                        yield return closeEvent;
                    }

                    if (settled.ReadyConversationId is not null)
                    {
                        continue;
                    }
                }

                // Stop here: the model resumes once every gated call has been settled and the whole turn's results are written together.
                yield break;
            }

            var summaries = new List<ToolResultSummary>();
            foreach (var call in completed.ToolCalls)
            {
                var callTool = toolRegistry.Find(call.ToolName);
                var callDisplayName = callTool?.DisplayName ?? call.ToolName;
                var callEffect = callTool?.Effect ?? ToolEffect.Neutral;
                var callStarted = new AiChatToolStarted(conversationId, call.ToolUseId, call.ToolName, callDisplayName, callEffect);
                if (holdEvents) held.Add(callStarted);
                else yield return callStarted;

                var toolStartedAt = Stopwatch.GetTimestamp();
                var toolSummary = await toolExecutor.ExecuteAsync(userId, conversationId, call.ToolUseId, call.ToolName, call.InputJson, turnToken);
                LogToolResult(profile, conversationId, call, toolSummary, Stopwatch.GetElapsedTime(toolStartedAt));
                Settle(conversationId, call, toolSummary, autoSaved, autoSavePolicy);
                summaries.Add(toolSummary);

                var callCompleted = new AiChatToolCompleted(
                    conversationId, call.ToolUseId, call.ToolName, callDisplayName, callEffect, toolSummary.Success, toolSummary.AffectedCount, toolSummary.Resources);
                if (holdEvents) held.Add(callCompleted);
                else yield return callCompleted;
            }

            var toolResultSequence = await conversations.GetNextSequenceNumberAsync(conversationId, turnToken);
            conversations.AddMessage(ConversationMessageFactory.CreateToolResultMessage(conversationId, toolResultSequence, summaries));
            await unitOfWork.SaveChangesAsync(turnToken);
            await conversations.TouchLastMessageAtAsync(conversationId, DateTimeOffset.UtcNow, turnToken);
            foreach (var heldEvent in held)
            {
                yield return heldEvent;
            }

            if (profile.TerminalToolName is { } terminal && summaries.Any(s => s.ToolName == terminal && s.Success))
            {
                logger.LogInformation(
                    "[{ClassName}] {Kind} conversation {ConversationId} finished with {Terminal} after {Iterations} model turns in this run",
                    nameof(ChatTurnLoop), profile.Kind, conversationId, terminal, iteration + 1);
                outcome.TerminalToolCompleted = true;
                yield break;
            }

            await compaction.CompactIfNeededAsync(conversationId, userId, cancellationToken);
            // Loop again - the tool results just persisted are picked up as live context above.
        }

        logger.LogWarning("[{ClassName}] {Kind} conversation {ConversationId} hit the {Max}-iteration cap", nameof(ChatTurnLoop), profile.Kind, conversationId, MaxLoopIterations);
        yield return new AiChatError("Stopped after too many tool-use iterations.");
    }

    /// <summary>The gated calls of this turn that may run without approval, by tool use id, with what each reserved of the reply's limits.</summary>
    private async Task<Dictionary<string, (AutoSaveKind Kind, int Count)>> ReserveAutoSavesAsync(
        Guid userId, Guid conversationId, IReadOnlyList<ToolCallRequestedEvent> calls, AutoSavePolicy policy, CancellationToken cancellationToken)
    {
        var reserved = new Dictionary<string, (AutoSaveKind, int)>();
        foreach (var call in calls.Where(c => c.RequiresApproval))
        {
            if (toolRegistry.Find(call.ToolName) is not IAutoSaveTool tool)
            {
                continue;
            }

            try
            {
                if (await tool.AutoSaveCountAsync(userId, call.InputJson, cancellationToken) is { } count && policy.TryReserve(tool.AutoSaveKind, count))
                {
                    reserved[call.ToolUseId] = (tool.AutoSaveKind, count);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Asking is always safe.
                logger.LogWarning(ex, "[{ClassName}] Could not tell whether {Tool} may auto-save in conversation {ConversationId}; asking for approval",
                    nameof(ChatTurnLoop), call.ToolName, conversationId);
            }
        }

        return reserved;
    }

    private void Settle(
        Guid conversationId, ToolCallRequestedEvent call, ToolResultSummary summary,
        Dictionary<string, (AutoSaveKind Kind, int Count)> autoSaved, AutoSavePolicy policy)
    {
        if (!autoSaved.TryGetValue(call.ToolUseId, out var reservation))
        {
            return;
        }

        if (!summary.Success)
        {
            policy.Release(reservation.Kind, reservation.Count);
            return;
        }

        logger.LogInformation("[{ClassName}] Auto-saved: {Tool} ran without approval in conversation {ConversationId}, affecting {Affected}",
            nameof(ChatTurnLoop), call.ToolName, conversationId, summary.AffectedCount);
    }

    /// <summary>
    /// One line per model turn, with everything needed to see where tokens and time go: what was sent (history size, images still in
    /// context, tool and system prompt size) and what came back (tokens by kind, stop reason, tool calls). Search by conversation id to
    /// follow one conversion; the interview and the chat that started it are separate conversations.
    /// </summary>
    private void LogTurn(
        AgentProfile profile, Guid conversationId, int iteration, IReadOnlyList<ChatMessage> messages, IReadOnlyList<AiToolSpec> tools,
        TurnCompletedEvent completed, TimeSpan elapsed)
    {
        var usage = completed.Usage;
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "[{ClassName}] Turn {Kind} conv={ConversationId} iter={Iteration} model={Model} effort={Effort} stop={StopReason} " +
                "in={InputTokens} out={OutputTokens} cacheWrite={CacheWriteTokens} cacheRead={CacheReadTokens} " +
                "msgs={Messages} imagesInContext={Images} tools={ToolCount} toolSchemaChars={ToolSchemaChars} systemChars={SystemChars} " +
                "calls=[{ToolCalls}] ms={ElapsedMs}",
                nameof(ChatTurnLoop), profile.Kind, conversationId, iteration, usage.Model, profile.Effort ?? "default", completed.StopReason,
                usage.InputTokens, usage.OutputTokens, usage.CacheCreationInputTokens, usage.CacheReadInputTokens,
                messages.Count, messages.Sum(m => m.Content.Count(b => b is ImageContentBlock)),
                tools.Count, tools.Sum(t => t.Name.Length + t.Description.Length + t.JsonSchema.Length), profile.SystemPrompt.Length,
                string.Join(",", completed.ToolCalls.Select(c => c.ToolName)), (long)elapsed.TotalMilliseconds);
        }

        if (completed.StopReason is not ("end_turn" or "tool_use"))
        {
            logger.LogWarning(
                "[{ClassName}] {Kind} conversation {ConversationId} turn ended with stop reason {StopReason} ({OutputTokens} output tokens)",
                nameof(ChatTurnLoop), profile.Kind, conversationId, completed.StopReason, usage.OutputTokens);
        }
    }

    private void LogToolResult(AgentProfile profile, Guid conversationId, ToolCallRequestedEvent call, ToolResultSummary summary, TimeSpan elapsed)
    {
        const string template = "[{ClassName}] Tool {Tool} {Outcome} {Kind} conv={ConversationId} inputChars={InputChars} resultChars={ResultChars} ms={ElapsedMs}";
        if (summary.Success)
        {
            logger.LogInformation(template, nameof(ChatTurnLoop), call.ToolName, "ok", profile.Kind, conversationId,
                call.InputJson.Length, summary.ResultJson.Length, (long)elapsed.TotalMilliseconds);
            return;
        }

        logger.LogWarning(template, nameof(ChatTurnLoop), call.ToolName, "FAILED", profile.Kind, conversationId,
            call.InputJson.Length, summary.ResultJson.Length, (long)elapsed.TotalMilliseconds);
    }

    private static string BuildSystemPrompt(AgentProfile profile, ConversationSummary? summary) => summary is null
        ? profile.SystemPrompt
        : $"{profile.SystemPrompt}\n\nSummary of earlier context in this conversation:\n{summary.Content}";
}
