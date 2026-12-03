using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Application.Services;
using Ai.Application.Services.ToolInteractions;
using Ai.Domain.Models;
using Ai.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Sessions.Application.Services;
using Sessions.Application.Tools;

namespace SwimRebase.Tests.Ai;

/// <summary>Stopping a reply, and a new message interrupting one, over the real orchestrator, loop and run gate with a scripted model.</summary>
public class StopAndInterruptTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>A plain tool that asks for a stop while it runs, and waits until the reply has noticed: a stop that lands while tools run.</summary>
    private sealed class StopWhileRunningTool(Func<Task> stop) : IAiTool
    {
        public const string ToolName = "stop_while_running";

        public string Name => ToolName;

        public string DisplayName => "Working";

        public ToolEffect Effect => ToolEffect.Neutral;

        public string Description => "Test tool.";

        public string JsonSchema => """{"type":"object"}""";

        public bool RequiresApproval => false;

        public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, string inputJson, CancellationToken cancellationToken)
        {
            await stop();
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            return new ToolExecutionResult("""{"ok":true}""", 1);
        }
    }

    internal sealed class Rig
    {
        public readonly InMemoryConversationRepository Conversations = new();
        public readonly InMemoryToolExecutionRepository ToolExecutions;
        public readonly InMemoryTimedSwimRepository Swims = new();
        public readonly InMemoryConversationRunLease Lease = new();
        public readonly ScriptedChatClient Model;
        public readonly ChatOrchestrator Orchestrator;
        public readonly ConversationRunner Runner;
        public readonly ConversationManagementService Management;
        public readonly Guid ChatId = Guid.NewGuid();

        public Rig(params ScriptedReply[] script)
        {
            ToolExecutions = new InMemoryToolExecutionRepository(Conversations);
            var unitOfWork = new NoOpUnitOfWork();
            var service = new TimedSwimService(Swims, new InMemorySessionRepository(), unitOfWork);
            var registry = new AiToolRegistry(
            [
                new AskUserQuestionTool(), new CreateTimedSwimsAiTool(service),
                new StopWhileRunningTool(() => Lease.RequestStopAsync(ChatId, CancellationToken.None)),
            ]);
            var profiles = new AgentProfileProvider([]);
            var executor = new ToolExecutor(registry);
            var closer = new ToolTurnCloser(ToolExecutions, Conversations, registry, unitOfWork, new NoOpCompaction(), executor);
            var resolver = new GatedToolApprovalResolver(closer, ToolExecutions, Conversations, registry, profiles, []);
            IToolInteraction[] interactions = [new ApprovalInteraction(), new QuestionInteraction()];
            var usage = new InMemoryTokenUsageRepository();
            Model = new ScriptedChatClient(script);
            var loop = new ChatTurnLoop(
                Conversations, ToolExecutions, usage, unitOfWork, Model, registry,
                new NoOpCompaction(), executor, closer, profiles, interactions, NullLogger<ChatTurnLoop>.Instance);
            Runner = new ConversationRunner(loop, resolver, new SubAgentFollowUp(ToolExecutions, Conversations, registry, [], unitOfWork), Conversations, []);
            var gate = new ChatRunGate(Lease)
            {
                WatchInterval = TimeSpan.FromMilliseconds(20),
                AcquireRetryInterval = TimeSpan.FromMilliseconds(10),
                InterruptWait = TimeSpan.FromSeconds(5),
            };
            Orchestrator = new ChatOrchestrator(
                Conversations, ToolExecutions, new InMemoryUploadedImageRepository(), unitOfWork, new NoOpCompaction(), new NoOpAiUserProvisioningService(),
                resolver, Runner, registry, new NoOpEventTracker(), new FakeTitler(TitleResult.None), usage, runGate: gate);
            Management = new ConversationManagementService(
                Conversations, ToolExecutions, unitOfWork, NullLogger<ConversationManagementService>.Instance, Lease);

            Conversations.Add(new Conversation { Id = ChatId, UserId = UserId, CreatedAt = DateTimeOffset.UtcNow, LastMessageAt = DateTimeOffset.UtcNow });
        }

        public Task<List<AiChatEvent>> SendAsync(string text = "25 free 11.2") =>
            Collect(Orchestrator.SendUserMessageAsync(UserId, ChatId, text, null, CancellationToken.None));

        public IReadOnlyList<ConversationMessage> History() => Conversations.Messages.OrderBy(m => m.SequenceNumber).ToList();

        public IReadOnlyList<ToolResultContentBlock> Results() => History()
            .Where(m => m.Role == MessageRole.Tool)
            .SelectMany(m => ChatContentJson.Deserialize(m.RawContentJson).OfType<ToolResultContentBlock>())
            .ToList();

        public static async Task<List<AiChatEvent>> Collect(IAsyncEnumerable<AiChatEvent> stream)
        {
            var events = new List<AiChatEvent>();
            await foreach (var e in stream)
            {
                events.Add(e);
            }

            return events;
        }
    }

    private static readonly ScriptedReply Done = ScriptedReply.Say("Done.");

    private static string OneSwim => """{"swims":[{"performedOn":"2026-12-01","course":"scm","dist":25,"stroke":"free","mode":"swim","seconds":11.2}]}""";

    [Fact]
    public async Task Stop_ends_the_reply_with_a_stopped_event_and_keeps_the_text_written_so_far()
    {
        var rig = new Rig(ScriptedReply.HangAfter("You swam a 25 in"));

        var sending = rig.SendAsync();
        await rig.Model.Hanging.Task.WaitAsync(Timeout);
        var stop = await rig.Management.StopAsync(UserId, rig.ChatId, CancellationToken.None);
        var events = await sending.WaitAsync(Timeout);

        Assert.Equal(StopReplyResult.Stopping, stop);
        Assert.Equal(rig.ChatId, Assert.IsType<AiChatStopped>(events[^1]).ConversationId);
        var kept = rig.History()[^1];
        Assert.Equal((MessageRole.Assistant, "You swam a 25 in", true), (kept.Role, kept.Content, kept.Stopped));
        Assert.False(rig.Lease.IsHeld(rig.ChatId));
    }

    [Fact]
    public async Task Stopping_when_nothing_runs_says_so()
    {
        var rig = new Rig();

        Assert.Equal(StopReplyResult.NothingRunning, await rig.Management.StopAsync(UserId, rig.ChatId, CancellationToken.None));
        Assert.Equal(StopReplyResult.NotFound, await rig.Management.StopAsync(Guid.NewGuid(), rig.ChatId, CancellationToken.None));
    }

    [Fact]
    public async Task A_new_message_stops_the_running_reply_and_is_then_answered()
    {
        var rig = new Rig(ScriptedReply.HangAfter("Logging that now"), Done);

        var first = rig.SendAsync("25 free 11.2");
        await rig.Model.Hanging.Task.WaitAsync(Timeout);
        var second = await rig.SendAsync("Actually it was 11.4").WaitAsync(Timeout);
        var firstEvents = await first.WaitAsync(Timeout);

        Assert.IsType<AiChatStopped>(firstEvents[^1]);
        Assert.Contains(second, e => e is AiChatCompleted);
        Assert.DoesNotContain(second, e => e is AiChatError);
        var history = rig.History();
        Assert.Equal(
            [(MessageRole.User, false), (MessageRole.Assistant, true), (MessageRole.User, false), (MessageRole.Assistant, false)],
            history.Select(m => (m.Role, m.Stopped)));
        Assert.Equal(history.Count, history.Select(m => m.SequenceNumber).Distinct().Count());
    }

    [Fact]
    public async Task A_stop_while_tools_run_keeps_their_results_and_asks_the_model_nothing_more()
    {
        var rig = new Rig(ScriptedReply.Call(StopWhileRunningTool.ToolName, "{}"), Done);

        var events = await rig.SendAsync().WaitAsync(Timeout);

        Assert.IsType<AiChatStopped>(events[^1]);
        Assert.True(Assert.Single(events.OfType<AiChatToolCompleted>()).Success);
        Assert.False(Assert.Single(rig.Results()).IsError);
        Assert.Equal(1, rig.Model.Remaining);
    }

    [Fact]
    public async Task A_message_while_an_approval_waits_declines_it_without_resuming_the_old_reply()
    {
        var rig = new Rig(ScriptedReply.Call(CreateTimedSwimsTool.Name, OneSwim), Done);
        await rig.SendAsync("Log 25 free 11.2");
        var waiting = Assert.Single(rig.ToolExecutions.Requests);

        var events = await rig.SendAsync("Never mind");

        var resolved = Assert.Single(events.OfType<AiChatPermissionResolved>());
        Assert.Equal((waiting.Id, false), (resolved.ToolExecutionRequestId, resolved.Approved));
        Assert.Equal(ToolExecutionStatus.Denied, waiting.Status);
        Assert.Empty(rig.Swims.Swims);
        Assert.Contains(ChatOrchestrator.MovedOnReason, Assert.Single(rig.Results()).ResultJson);
        Assert.Contains(events, e => e is AiChatCompleted);
        Assert.Equal(0, rig.Model.Remaining);
        Assert.Equal(2, rig.Model.Requests.Count);
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.User, MessageRole.Assistant], rig.History().Select(m => m.Role));
    }

    [Fact]
    public async Task A_message_while_a_question_waits_leaves_it_unanswered()
    {
        var rig = new Rig(ScriptedReply.Call(AiToolNames.AskUserQuestion, """{"question":"Which day?"}"""), Done);
        await rig.SendAsync("Log a swim");

        await rig.SendAsync("It was today");

        Assert.Equal(GatedToolApprovalResolver.UnansweredResult, Assert.Single(rig.Results()).ResultJson);
        Assert.Equal(ToolExecutionStatus.Approved, Assert.Single(rig.ToolExecutions.Requests).Status);
    }

    [Fact]
    public async Task A_sub_agent_waiting_on_the_user_still_blocks_a_new_message()
    {
        var rig = new Rig(Done);
        var parent = new ToolExecutionRequest
        {
            Id = Guid.NewGuid(), ConversationId = rig.ChatId, UserId = UserId, AssistantMessageId = Guid.NewGuid(), AnthropicToolUseId = "toolu_sub",
            ToolName = "convert_swim_board", InputJson = "{}", Status = ToolExecutionStatus.InProgress, CreatedAt = DateTimeOffset.UtcNow,
        };
        var child = new Conversation { Id = Guid.NewGuid(), UserId = UserId, Kind = "swim_board", ParentToolExecutionRequestId = parent.Id };
        rig.ToolExecutions.Add(parent);
        rig.Conversations.Add(child);
        rig.ToolExecutions.Add(new ToolExecutionRequest
        {
            Id = Guid.NewGuid(), ConversationId = child.Id, UserId = UserId, AssistantMessageId = Guid.NewGuid(), AnthropicToolUseId = "toolu_q",
            ToolName = AiToolNames.AskUserQuestion, InputJson = "{}", Status = ToolExecutionStatus.PendingApproval, CreatedAt = DateTimeOffset.UtcNow,
        });

        var events = await rig.SendAsync();

        Assert.IsType<AiChatError>(Assert.Single(events));
        Assert.Equal(ToolExecutionStatus.InProgress, parent.Status);
        Assert.Empty(rig.Conversations.Messages);
        Assert.False(rig.Lease.IsHeld(rig.ChatId));
    }

    [Fact]
    public async Task Deciding_a_request_while_a_reply_runs_is_refused_rather_than_interrupting()
    {
        var rig = new Rig(ScriptedReply.HangAfter("Thinking"));
        var request = new ToolExecutionRequest
        {
            Id = Guid.NewGuid(), ConversationId = rig.ChatId, UserId = UserId, AssistantMessageId = Guid.NewGuid(), AnthropicToolUseId = "toolu_x",
            ToolName = CreateTimedSwimsTool.Name, InputJson = OneSwim, Status = ToolExecutionStatus.PendingApproval, CreatedAt = DateTimeOffset.UtcNow,
        };
        rig.ToolExecutions.Add(request);
        // The running reply was started straight through the runner, under the chat's lease, as a resumed reply would be.
        var held = await new ChatRunGate(rig.Lease) { WatchInterval = TimeSpan.FromMilliseconds(20) }.TryStartAsync(rig.ChatId, interrupt: false, CancellationToken.None);
        Assert.NotNull(held);

        var events = await Rig.Collect(rig.Orchestrator.ResolveToolApprovalAsync(UserId, request.Id, approve: true, null, CancellationToken.None));
        await held.DisposeAsync();

        Assert.Equal(ChatOrchestrator.BusyError, Assert.IsType<AiChatError>(Assert.Single(events)).Message);
        Assert.Equal(ToolExecutionStatus.PendingApproval, request.Status);
    }

    [Fact]
    public async Task A_client_leaving_after_approving_still_leaves_the_write_and_its_result_saved()
    {
        var rig = new Rig(ScriptedReply.Call(CreateTimedSwimsTool.Name, OneSwim), Done);
        await rig.SendAsync("Log it");
        var request = Assert.Single(rig.ToolExecutions.Requests);
        using var connection = new CancellationTokenSource();

        await foreach (var e in rig.Orchestrator.ResolveToolApprovalAsync(UserId, request.Id, approve: true, null, connection.Token))
        {
            if (e is AiChatToolCompleted)
            {
                await connection.CancelAsync();
                break;
            }
        }

        Assert.Single(rig.Swims.Swims);
        Assert.Equal(ToolExecutionStatus.Executed, request.Status);
        Assert.False(Assert.Single(rig.Results()).IsError);
        Assert.False(rig.Lease.IsHeld(rig.ChatId));
    }

    [Fact]
    public async Task A_lease_left_by_a_dead_run_is_taken_over()
    {
        var clock = new ManualClock();
        var lease = new InMemoryConversationRunLease(clock);
        var chat = Guid.NewGuid();

        Assert.True(await lease.TryAcquireAsync(chat, Guid.NewGuid(), CancellationToken.None));
        Assert.False(await lease.TryAcquireAsync(chat, Guid.NewGuid(), CancellationToken.None));
        clock.Now += ConversationRunLeaseTimings.StaleAfter + TimeSpan.FromSeconds(1);
        Assert.True(await lease.TryAcquireAsync(chat, Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task A_run_that_lost_its_lease_is_told_to_stop()
    {
        var lease = new InMemoryConversationRunLease();
        var chat = Guid.NewGuid();
        var run = Guid.NewGuid();
        await lease.TryAcquireAsync(chat, run, CancellationToken.None);

        Assert.True(await lease.HeartbeatAsync(chat, run, CancellationToken.None));
        await lease.RequestStopAsync(chat, CancellationToken.None);
        Assert.False(await lease.HeartbeatAsync(chat, run, CancellationToken.None));
        Assert.False(await lease.HeartbeatAsync(chat, Guid.NewGuid(), CancellationToken.None));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
