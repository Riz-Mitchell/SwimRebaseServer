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
            if (cancellationToken.IsCancellationRequested)
            {
                // Stopped, or the client left, between steps. Everything so far is saved, so there is nothing to tidy up.
                logger.LogInformation("[{ClassName}] Conversation {ConversationId} reply stopped before model turn {Iteration}", nameof(ChatTurnLoop), conversationId, iteration);
                yield break;
            }

            var summary = await conversations.GetLatestSummaryAsync(conversationId, cancellationToken);
            var liveMessages = await conversations.GetLiveContextMessagesAsync(conversationId, cancellationToken);
            var storedMessages = ChatContextMapper.ToChatMessages(liveMessages);
            var chatMessages = profile.Kind == ConversationKinds.Chat
                ? ChatContextMapper.ReplaceFinishedImages(storedMessages, imageToolNames)
                : storedMessages;

            var textBuffer = new StringBuilder();
            TurnCompletedEvent? completed = null;
            var faulted = false;
            var cut = false;

            yield return new AiChatTurnStarted(conversationId);

            var turnStartedAt = Stopwatch.GetTimestamp();

            var stream = chatClient.StreamTurnAsync(
                new ChatTurnRequest(
                    chatMessages, BuildSystemPrompt(profile, summary), tools,
                    Model: profile.Model, MaxTokens: profile.MaxTokens,
                    PromptCaching: profile.PromptCaching, RequireToolUse: profile.RequireToolUse, Effort: profile.Effort),
                cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    var (hasNext, stopped) = await NextAsync(stream, cancellationToken);
                    if (!hasNext)
                    {
                        cut = stopped;
                        break;
                    }

                    switch (stream.Current)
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
            }
            finally
            {
                await stream.DisposeAsync();
                if (completed is null)
                {
                    // Cut off part-way (a stop, the client leaving, a failed stream): keep what the user already saw.
                    await SaveStoppedReplyAsync(conversationId, textBuffer.ToString());
                }
            }

            if (cut)
            {
                logger.LogInformation("[{ClassName}] Conversation {ConversationId} reply stopped while the model was writing ({Chars} chars kept)",
                    nameof(ChatTurnLoop), conversationId, textBuffer.Length);
                yield break;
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

            if (completed.Refused)
            {
                // A declined turn can arrive with no content, or cut off mid tool call. It is kept as plain text, so the history stays
                // valid to replay (an empty assistant message, or a tool call with no result, is rejected on every later turn).
                logger.LogWarning("[{ClassName}] {Kind} conversation {ConversationId} turn was declined by the model (category={Category}, {Chars} chars written)",
                    nameof(ChatTurnLoop), profile.Kind, conversationId, completed.RefusalCategory ?? "none", textBuffer.Length);
                if (textBuffer.Length == 0)
                {
                    textBuffer.Append(RefusalReply);
                    yield return new AiChatTextDelta(RefusalReply);
                }

                completed = completed with
                {
                    ToolCalls = [],
                    FullText = textBuffer.ToString(),
                    AssistantRawContentJson = ChatContentJson.Serialize([new TextContentBlock(textBuffer.ToString())]),
                };
            }

            // The reply is complete and paid for: it is kept whatever happens to the client from here.
            tokenUsage.Add(ConversationMessageFactory.CreateUsageRecord(userId, conversationId, completed.Usage));
            var assistantSequence = await conversations.GetNextSequenceNumberAsync(conversationId, CancellationToken.None);
            var assistantMessage = ConversationMessageFactory.CreateAssistantMessage(
                conversationId, assistantSequence, textBuffer.ToString(), completed.AssistantRawContentJson);
            conversations.AddMessage(assistantMessage);
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
            await conversations.TouchLastMessageAtAsync(conversationId, DateTimeOffset.UtcNow, CancellationToken.None);

            var usageEvent = new AiChatUsage(
                conversationId,
                completed.Usage.Model,
                completed.Usage.InputTokens,
                completed.Usage.OutputTokens,
                completed.Usage.CacheCreationInputTokens,
                completed.Usage.CacheReadInputTokens);

            if (completed.ToolCalls.Count == 0)
            {
                if (profile.RequireToolUse)
                {
                    logger.LogWarning(
                        "[{ClassName}] {Kind} conversation {ConversationId} answered in prose although its profile requires a tool call (stop={StopReason}, {OutputTokens} output tokens)",
                        nameof(ChatTurnLoop), profile.Kind, conversationId, completed.StopReason, completed.Usage.OutputTokens);
                }

                outcome.EndedWithoutToolCall = true;
                yield return usageEvent;
                yield return new AiChatCompleted(conversationId, assistantMessage.Id);
                yield break;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // Stopped as the model finished asking for tools: none of them runs, and the history says so.
                await CloseUnrunCallsAsync(conversationId, completed.ToolCalls);
                yield return usageEvent;
                yield break;
            }

            var autoSaved = conversation.AutoSave
                ? await ReserveAutoSavesAsync(userId, conversationId, completed.ToolCalls, autoSavePolicy, CancellationToken.None)
                : [];
            var gated = completed.ToolCalls.Where(c => c.RequiresApproval && !autoSaved.ContainsKey(c.ToolUseId)).ToList();
            var plain = completed.ToolCalls.Where(c => !gated.Contains(c)).ToList();

            // Announce the calls about to run. Nothing has run yet, so a client leaving here only needs the calls closed as not run.
            var announced = false;
            try
            {
                yield return usageEvent;
                foreach (var call in plain)
                {
                    var (displayName, effect) = Describe(call);
                    yield return new AiChatToolStarted(conversationId, call.ToolUseId, call.ToolName, displayName, effect);
                }

                announced = true;
            }
            finally
            {
                if (!announced)
                {
                    await CloseUnrunCallsAsync(conversationId, completed.ToolCalls);
                }
            }

            // From the first run to the save, nothing is streamed and nothing is cancelled: a stop or a client leaving takes effect once every
            // result is stored, so no write is ever left without a result in the history (which would also block the chat for good).
            var held = new List<AiChatEvent>();
            var summaries = new List<ToolResultSummary>();
            foreach (var call in plain)
            {
                var (displayName, effect) = Describe(call);
                var toolStartedAt = Stopwatch.GetTimestamp();
                var toolSummary = await toolExecutor.ExecuteAsync(userId, conversationId, call.ToolUseId, call.ToolName, call.InputJson, CancellationToken.None);
                LogToolResult(profile, conversationId, call, toolSummary, Stopwatch.GetElapsedTime(toolStartedAt));
                Settle(conversationId, call, toolSummary, autoSaved, autoSavePolicy);
                summaries.Add(toolSummary);
                held.Add(new AiChatToolCompleted(
                    conversationId, call.ToolUseId, call.ToolName, displayName, effect, toolSummary.Success, toolSummary.AffectedCount, toolSummary.Resources));
            }

            if (gated.Count > 0)
            {
                logger.LogInformation("[{ClassName}] Conversation {ConversationId} raised {GatedCount} gated call(s): {Tools}",
                    nameof(ChatTurnLoop), conversationId, gated.Count, string.Join(",", gated.Select(c => c.ToolName)));
                // A turn can mix gated calls with plain ones, and the model needs every tool_use in the turn answered together. The plain
                // ones have run; record them as already-settled requests alongside the gated ones, so whichever call settles the turn last
                // folds everyone's result into the one tool_result message.
                for (var i = 0; i < plain.Count; i++)
                {
                    var settledRequest = ConversationMessageFactory.CreateToolExecutionRequest(conversationId, userId, assistantMessage.Id, plain[i]);
                    settledRequest.Status = summaries[i].Success ? ToolExecutionStatus.Executed : ToolExecutionStatus.Failed;
                    settledRequest.ResultJson = summaries[i].ResultJson;
                    settledRequest.AffectedCount = summaries[i].AffectedCount;
                    settledRequest.ResolvedAt = DateTimeOffset.UtcNow;
                    toolExecutions.Add(settledRequest);
                }

                var raised = new List<ToolExecutionRequest>();
                foreach (var call in gated)
                {
                    var request = ConversationMessageFactory.CreateToolExecutionRequest(conversationId, userId, assistantMessage.Id, call);
                    toolExecutions.Add(request);
                    raised.Add(request);

                    var tool = toolRegistry.Find(call.ToolName);
                    var interaction = interactions.First(i => i.Kind == (tool?.Interaction ?? ToolInteractionKind.Approval));
                    held.AddRange(await interaction.RaiseAsync(new ToolRaiseContext(userId, conversationId, call, request, tool, outcome), CancellationToken.None));
                }

                // Saved before the app hears of any request, so an approval card always refers to a stored request.
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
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

            var toolResultSequence = await conversations.GetNextSequenceNumberAsync(conversationId, CancellationToken.None);
            conversations.AddMessage(ConversationMessageFactory.CreateToolResultMessage(conversationId, toolResultSequence, summaries));
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
            await conversations.TouchLastMessageAtAsync(conversationId, DateTimeOffset.UtcNow, CancellationToken.None);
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

            if (cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("[{ClassName}] Conversation {ConversationId} reply stopped after its tools ran", nameof(ChatTurnLoop), conversationId);
                yield break;
            }

            await compaction.CompactIfNeededAsync(conversationId, userId, cancellationToken);
            // Loop again - the tool results just persisted are picked up as live context above.
        }

        logger.LogWarning("[{ClassName}] {Kind} conversation {ConversationId} hit the {Max}-iteration cap", nameof(ChatTurnLoop), profile.Kind, conversationId, MaxLoopIterations);
        yield return new AiChatError("Stopped after too many tool-use iterations.");
    }

    /// <summary>Shown and kept in place of a reply the model declined to write.</summary>
    public const string RefusalReply = "Sorry, I can't help with that request.";

    public const string NotRunToolResult ="Not run: the user stopped the reply before this ran.";

    /// <summary>The next stream event; a stream ended by cancellation (which can surface as an I/O error from the client) reports Stopped.</summary>
    private static async Task<(bool HasNext, bool Stopped)> NextAsync(IAsyncEnumerator<ChatStreamEvent> stream, CancellationToken cancellationToken)
    {
        try
        {
            return (await stream.MoveNextAsync(), false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return (false, true);
        }
    }

    private (string DisplayName, ToolEffect Effect) Describe(ToolCallRequestedEvent call)
    {
        var tool = toolRegistry.Find(call.ToolName);
        return (tool?.DisplayName ?? call.ToolName, tool?.Effect ?? ToolEffect.Neutral);
    }

    /// <summary>Keeps the text of a reply cut off part-way, marked stopped. Never throws: it runs while the reply is being torn down.</summary>
    private async Task SaveStoppedReplyAsync(Guid conversationId, string text)
    {
        // The model API rejects an assistant message that ends in whitespace or is empty.
        text = text.TrimEnd();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            var sequence = await conversations.GetNextSequenceNumberAsync(conversationId, CancellationToken.None);
            var message = ConversationMessageFactory.CreateAssistantMessage(conversationId, sequence, text, ChatContentJson.Serialize([new TextContentBlock(text)]));
            message.Stopped = true;
            conversations.AddMessage(message);
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
            await conversations.TouchLastMessageAtAsync(conversationId, DateTimeOffset.UtcNow, CancellationToken.None);
            logger.LogInformation("[{ClassName}] Kept {Chars} chars of a stopped reply in conversation {ConversationId}", nameof(ChatTurnLoop), text.Length, conversationId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{ClassName}] Could not keep the stopped reply in conversation {ConversationId}", nameof(ChatTurnLoop), conversationId);
        }
    }

    /// <summary>Gives each call a "not run" result, so the history stays valid. Never throws: it can run while the reply is being torn down.</summary>
    private async Task CloseUnrunCallsAsync(Guid conversationId, IReadOnlyList<ToolCallRequestedEvent> calls)
    {
        try
        {
            var sequence = await conversations.GetNextSequenceNumberAsync(conversationId, CancellationToken.None);
            conversations.AddMessage(ConversationMessageFactory.CreateUnfinishedToolResultMessage(
                conversationId, sequence, calls.Select(c => (c.ToolUseId, c.ToolName)), toolRegistry, NotRunToolResult));
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("[{ClassName}] Conversation {ConversationId} stopped before {Count} tool call(s) ran; closed them as not run",
                nameof(ChatTurnLoop), conversationId, calls.Count);
        }
        catch (Exception ex)
        {
            // The next message repairs it (see ChatOrchestrator).
            logger.LogWarning(ex, "[{ClassName}] Could not close the unrun tool calls in conversation {ConversationId}", nameof(ChatTurnLoop), conversationId);
        }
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
