using System.Text.Json;
using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Application.Services;
using Ai.Application.Services.ToolInteractions;
using Ai.Domain.Models;
using Ai.Infrastructure.Tools;
using Sessions.Application.Services;
using Sessions.Application.Tools;
using Sessions.Domain.Models;
using Shared.Application;

namespace SwimRebase.Tests.Ai;

/// <summary>Auto-save mode over the real chat loop and timed swim tools, with a scripted model.</summary>
public class AutoSaveTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Fails like a real save would if it were given a cancelled token.</summary>
    private sealed class CancellableUnitOfWork : IUnitOfWork
    {
        private readonly NoOpUnitOfWork _inner = new();

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<IUnitOfWorkTransaction> BeginTransactionAsync(CancellationToken cancellationToken) => _inner.BeginTransactionAsync(cancellationToken);
    }

    private sealed class Rig
    {
        public readonly InMemoryConversationRepository Conversations = new();
        public readonly InMemoryToolExecutionRepository ToolExecutions;
        public readonly InMemoryTimedSwimRepository Swims = new();
        public readonly Clock Clock = new();
        public readonly TimedSwimService Service;
        public readonly ConversationRunner Runner;
        public readonly ChatOrchestrator Orchestrator;
        public readonly Guid ChatId = Guid.NewGuid();

        public Rig(bool autoSave, params ScriptedReply[] script)
        {
            ToolExecutions = new InMemoryToolExecutionRepository(Conversations);
            var unitOfWork = new CancellableUnitOfWork();
            Service = new TimedSwimService(Swims, new InMemorySessionRepository(), unitOfWork, clock: Clock);
            var registry = new AiToolRegistry(
            [
                new AskUserQuestionTool(), new CreateTimedSwimsAiTool(Service), new FindTimedSwimsAiTool(Service),
                new UpdateTimedSwimAiTool(Service, Clock), new DeleteTimedSwimsAiTool(Service), new RestoreTimedSwimsAiTool(Service),
            ]);
            var profiles = new AgentProfileProvider([]);
            var executor = new ToolExecutor(registry);
            var closer = new ToolTurnCloser(ToolExecutions, Conversations, registry, unitOfWork, new NoOpCompaction(), executor);
            var resolver = new GatedToolApprovalResolver(closer, ToolExecutions, Conversations, registry, profiles, []);
            IToolInteraction[] interactions = [new ApprovalInteraction(), new QuestionInteraction()];
            var usage = new InMemoryTokenUsageRepository();
            var loop = new ChatTurnLoop(
                Conversations, ToolExecutions, usage, unitOfWork, new ScriptedChatClient(script), registry,
                new NoOpCompaction(), executor, closer, profiles, interactions, Microsoft.Extensions.Logging.Abstractions.NullLogger<ChatTurnLoop>.Instance);
            Runner = new ConversationRunner(loop, resolver, new SubAgentFollowUp(ToolExecutions, Conversations, registry, [], unitOfWork), Conversations, []);
            Orchestrator = new ChatOrchestrator(
                Conversations, ToolExecutions, new InMemoryUploadedImageRepository(), unitOfWork, new NoOpCompaction(), new NoOpAiUserProvisioningService(),
                resolver, Runner, registry, new NoOpEventTracker(), new FakeTitler(TitleResult.None), usage);

            Conversations.Add(new Conversation { Id = ChatId, UserId = UserId, AutoSave = autoSave, CreatedAt = Clock.Now, LastMessageAt = Clock.Now });
            Conversations.AddMessage(ConversationMessageFactory.CreateUserMessage(ChatId, 1, "Log it"));
        }

        public Task<List<AiChatEvent>> RunAsync() => Collect(Runner.RunAsync(UserId, ChatId, CancellationToken.None));

        public Task<List<AiChatEvent>> SendAsync(Guid? conversationId, bool autoSave = false, Guid? clientMessageId = null) =>
            Collect(Orchestrator.SendUserMessageAsync(UserId, conversationId, "25 free 11.2", null, CancellationToken.None, autoSave, clientMessageId));

        public async Task<TimedSwimView> SeedAsync(TimeSpan age = default)
        {
            Clock.Now -= age;
            var swim = (await Service.LogManyAsync(UserId, CreateTimedSwimsTool.Parse(Swims_(1)), default)).Single();
            Clock.Now += age;
            return swim;
        }

        public IReadOnlyList<ToolResultContentBlock> Results() => Conversations.Messages
            .Where(m => m.Role == MessageRole.Tool)
            .SelectMany(m => ChatContentJson.Deserialize(m.RawContentJson).OfType<ToolResultContentBlock>())
            .ToList();

        private static async Task<List<AiChatEvent>> Collect(IAsyncEnumerable<AiChatEvent> stream)
        {
            var events = new List<AiChatEvent>();
            await foreach (var e in stream)
            {
                events.Add(e);
            }

            return events;
        }
    }

    private static string Swims_(int count) => $$"""{"swims":[{{string.Join(',', Enumerable.Repeat(
        """{"performedOn":"2026-12-01","course":"scm","dist":25,"stroke":"free","mode":"swim","seconds":11.2}""", count))}}]}""";

    private static (string, string) Create(int count) => (CreateTimedSwimsTool.Name, Swims_(count));

    private static (string, string) Update(Guid id) => (UpdateTimedSwimTool.Name, $$"""{"id":"{{id}}","seconds":11.4}""");

    private static (string, string) Delete(params Guid[] ids) => (DeleteTimedSwimsTool.Name, JsonSerializer.Serialize(new { ids }));

    private static (string, string) Restore(params Guid[] ids) => (RestoreTimedSwimsTool.Name, JsonSerializer.Serialize(new { ids }));

    private static ScriptedReply Calls(params (string, string)[] calls) => new(string.Empty, calls);

    private static readonly ScriptedReply Done = ScriptedReply.Say("Done.");

    [Fact]
    public async Task Without_auto_save_every_write_asks_first()
    {
        var rig = new Rig(autoSave: false);
        var seeded = await rig.SeedAsync();
        var withSwim = new Rig(autoSave: false, Calls(Create(1), Update(seeded.Id), Delete(seeded.Id), Restore(seeded.Id)));

        var events = await withSwim.RunAsync();

        Assert.Equal(4, events.OfType<AiChatPermissionRequired>().Count());
        Assert.Empty(withSwim.Swims.Swims);
        Assert.Empty(events.OfType<AiChatToolCompleted>());
    }

    [Fact]
    public async Task Auto_save_logs_without_asking_and_does_not_claim_the_user_approved()
    {
        var rig = new Rig(autoSave: true, Calls(Create(2)), Done);

        var events = await rig.RunAsync();

        Assert.Empty(events.OfType<AiChatPermissionRequired>());
        Assert.Equal(2, rig.Swims.Swims.Count);
        Assert.Equal(2, Assert.Single(events.OfType<AiChatToolCompleted>()).Resources!.Count);
        Assert.DoesNotContain("approved", Assert.Single(rig.Results()).ResultJson);
        Assert.Contains(events, e => e is AiChatCompleted);
    }

    [Theory]
    [InlineData(AutoSavePolicy.MaxCreatedPerReply, 0)]
    [InlineData(AutoSavePolicy.MaxCreatedPerReply + 1, 1)]
    public async Task One_call_over_the_create_limit_asks(int count, int asked)
    {
        var rig = new Rig(autoSave: true, Calls(Create(count)), Done);

        var events = await rig.RunAsync();

        Assert.Equal(asked, events.OfType<AiChatPermissionRequired>().Count());
        Assert.Equal(asked == 0 ? count : 0, rig.Swims.Swims.Count);
    }

    [Fact]
    public async Task The_create_limit_covers_the_whole_reply_not_each_model_turn()
    {
        var rig = new Rig(autoSave: true, Calls(Create(6)), Calls(Create(6)));

        var events = await rig.RunAsync();

        Assert.Single(events.OfType<AiChatPermissionRequired>());
        Assert.Equal(6, rig.Swims.Swims.Count);
    }

    [Fact]
    public async Task A_call_that_fails_does_not_use_up_the_limit()
    {
        var invalid = Swims_(AutoSavePolicy.MaxCreatedPerReply).Replace("\"stroke\":\"free\",", "");
        var rig = new Rig(autoSave: true, Calls((CreateTimedSwimsTool.Name, invalid)), Calls(Create(AutoSavePolicy.MaxCreatedPerReply)), Done);

        var events = await rig.RunAsync();

        Assert.Empty(events.OfType<AiChatPermissionRequired>());
        Assert.Equal(AutoSavePolicy.MaxCreatedPerReply, rig.Swims.Swims.Count);
    }

    [Fact]
    public async Task Unreadable_input_fails_at_once_instead_of_asking_the_user()
    {
        var rig = new Rig(autoSave: true,
            Calls((CreateTimedSwimsTool.Name, "{\"swims\":7}"), (UpdateTimedSwimTool.Name, "{}"), Delete()), Done);

        var events = await rig.RunAsync();

        Assert.Empty(events.OfType<AiChatPermissionRequired>());
        Assert.Equal([true, true, true], rig.Results().Select(r => r.IsError));
    }

    [Theory]
    [InlineData(11, 0)]
    [InlineData(13, 1)]
    public async Task Only_a_recently_logged_swim_is_edited_without_asking(int hoursOld, int asked)
    {
        var seed = new Rig(autoSave: true);
        var swim = await seed.SeedAsync(TimeSpan.FromHours(hoursOld));
        var rig = new Rig(autoSave: true, Calls(Update(swim.Id)), Done);
        rig.Swims.Swims.AddRange(seed.Swims.Swims);
        rig.Clock.Now = seed.Clock.Now;

        var events = await rig.RunAsync();

        Assert.Equal(asked, events.OfType<AiChatPermissionRequired>().Count());
        Assert.Equal(asked == 0 ? 11.4 : 11.2, rig.Swims.Swims.Single().Seconds);
    }

    [Fact]
    public async Task A_second_edit_delete_or_restore_in_one_reply_asks_and_the_first_stays_saved()
    {
        var seed = new Rig(autoSave: true);
        Guid[] ids = [(await seed.SeedAsync()).Id, (await seed.SeedAsync()).Id];
        var rig = new Rig(autoSave: true,
            Calls(Update(ids[0]), Update(ids[1]), Delete(ids[0]), Delete(ids[1]), Restore(ids[0]), Restore(ids[1])));
        rig.Swims.Swims.AddRange(seed.Swims.Swims);
        rig.Clock.Now = seed.Clock.Now;

        var events = await rig.RunAsync();

        Assert.Equal(
            [UpdateTimedSwimTool.Name, DeleteTimedSwimsTool.Name, RestoreTimedSwimsTool.Name],
            events.OfType<AiChatPermissionRequired>().Select(p => p.ToolName));
        Assert.All(events.OfType<AiChatPermissionRequired>(), p => Assert.NotNull(p.Preview));
        Assert.Equal([11.4, 11.2], rig.Swims.Swims.Select(s => s.Seconds));
        Assert.All(rig.Swims.Swims, s => Assert.Null(s.DeletedAt));
        // The calls that ran are on record, so the turn can close once the others are decided.
        Assert.Equal(3, rig.ToolExecutions.Requests.Count(r => r.Status == ToolExecutionStatus.Executed));
        Assert.Equal(3, rig.ToolExecutions.Requests.Count(r => r.Status == ToolExecutionStatus.PendingApproval));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dropped_connection_still_leaves_a_stored_result_for_what_was_saved(bool alongsideAQuestion)
    {
        (string, string)[] calls = alongsideAQuestion ? [Create(1), (AiToolNames.AskUserQuestion, """{"question":"Which day?"}""")] : [Create(1)];
        var rig = new Rig(autoSave: true, Calls(calls), Done);
        using var connection = new CancellationTokenSource();

        // The client goes away at the first thing it hears once the tool has run: nothing after this point of the stream is run.
        await foreach (var e in rig.Runner.RunAsync(UserId, rig.ChatId, connection.Token))
        {
            if (e is AiChatToolCompleted or AiChatPermissionRequired or AiChatQuestionAsked)
            {
                await connection.CancelAsync();
                break;
            }
        }

        Assert.Single(rig.Swims.Swims);
        if (alongsideAQuestion)
        {
            Assert.Contains(rig.ToolExecutions.Requests, r => r.ToolName == CreateTimedSwimsTool.Name && r.Status == ToolExecutionStatus.Executed);
            Assert.Contains(rig.ToolExecutions.Requests, r => r.Status == ToolExecutionStatus.PendingApproval);
        }
        else
        {
            Assert.False(Assert.Single(rig.Results()).IsError);
        }
    }

    [Fact]
    public async Task A_client_leaving_before_the_tools_run_closes_them_as_not_run()
    {
        var rig = new Rig(autoSave: true, Calls(Create(1)), Done);
        using var connection = new CancellationTokenSource();

        await foreach (var e in rig.Runner.RunAsync(UserId, rig.ChatId, connection.Token))
        {
            if (e is AiChatToolStarted)
            {
                await connection.CancelAsync();
                break;
            }
        }

        Assert.Empty(rig.Swims.Swims);
        var result = Assert.Single(rig.Results());
        Assert.Equal((ChatTurnLoop.NotRunToolResult, true), (result.ResultJson, result.IsError));
    }

    [Fact]
    public async Task The_mode_follows_the_latest_message()
    {
        var rig = new Rig(autoSave: false, Calls(Create(1)), Done, Calls(Create(1)));
        rig.Conversations.Messages.Clear();

        await rig.SendAsync(rig.ChatId, autoSave: true);
        var second = await rig.SendAsync(rig.ChatId, autoSave: false);

        Assert.Single(rig.Swims.Swims);
        Assert.Single(second.OfType<AiChatPermissionRequired>());
    }

    [Fact]
    public async Task A_resent_message_runs_nothing_and_points_at_the_conversation()
    {
        var rig = new Rig(autoSave: true, Calls(Create(1)), Done);
        var messageId = Guid.NewGuid();

        var first = await rig.SendAsync(null, autoSave: true, messageId);
        var chats = rig.Conversations.Conversations.Count;
        var again = await rig.SendAsync(null, autoSave: true, messageId);

        var created = first.OfType<AiChatCompleted>().Single().ConversationId;
        Assert.Equal(created, Assert.IsType<AiChatDuplicateMessage>(Assert.Single(again)).ConversationId);
        Assert.Equal(chats, rig.Conversations.Conversations.Count);
        Assert.Single(rig.Swims.Swims);
    }

    [Fact]
    public async Task A_repeated_tool_call_adds_no_second_swim()
    {
        var rig = new Rig(autoSave: true);
        var tool = new CreateTimedSwimsAiTool(rig.Service);
        var context = new ToolExecutionContext(UserId, rig.ChatId, "toolu_9");

        var first = await tool.ExecuteAsync(context, Swims_(2), default);
        var again = await tool.ExecuteAsync(context, Swims_(2), default);

        Assert.Equal(first.Resources!.Select(r => r.Id), again.Resources!.Select(r => r.Id));
        Assert.Equal(2, rig.Swims.Swims.Count);
    }

    [Fact]
    public async Task An_interrupted_turn_is_closed_when_the_next_message_arrives()
    {
        var rig = new Rig(autoSave: false, Done);
        // A turn whose server crashed between the tool call and its result. Nothing holds the chat, so it can't still be running.
        rig.Conversations.AddMessage(ConversationMessageFactory.CreateAssistantMessage(
            rig.ChatId, 2, string.Empty, ChatContentJson.Serialize([new ToolUseContentBlock("toolu_lost", CreateTimedSwimsTool.Name, "{}")])));

        var events = await rig.SendAsync(rig.ChatId);

        Assert.Contains(events, e => e is AiChatCompleted);
        var result = Assert.Single(rig.Results());
        Assert.Equal(("toolu_lost", ChatOrchestrator.InterruptedToolResult, true), (result.ToolUseId, result.ResultJson, result.IsError));
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.Tool, MessageRole.User, MessageRole.Assistant],
            rig.Conversations.Messages.OrderBy(m => m.SequenceNumber).Select(m => m.Role));
    }
}
