using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Application.Options;
using Ai.Application.Services;
using Ai.Domain.Models;
using Microsoft.Extensions.Options;

namespace SwimRebase.Tests.Ai;

public class ChatCompactionTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static ConversationMessage Message(Guid conversationId, int sequence, MessageRole role, string text, params ChatContentBlock[] extra) => new()
    {
        Id = Guid.NewGuid(),
        ConversationId = conversationId,
        SequenceNumber = sequence,
        Role = role,
        Content = text,
        RawContentJson = ChatContentJson.Serialize([new TextContentBlock(text), .. extra]),
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static (ChatCompactionService Service, InMemoryConversationRepository Conversations, ScriptedChatClient Client, Guid ChatId) Rig(
        int maxLive, int retain, ScriptedReply? reply = null)
    {
        var client = new ScriptedChatClient(reply ?? ScriptedReply.Say("summary"));
        var (service, conversations, chatId, _) = RigWith(client, maxLive, retain);
        return (service, conversations, client, chatId);
    }

    private static (ChatCompactionService Service, InMemoryConversationRepository Conversations, Guid ChatId, InMemoryTokenUsageRepository Usage) RigWith(
        IAiChatClient client, int maxLive, int retain)
    {
        var conversations = new InMemoryConversationRepository();
        var usage = new InMemoryTokenUsageRepository();
        var service = new ChatCompactionService(
            conversations, usage, new NoOpUnitOfWork(), client, new AgentProfileProvider([]),
            Options.Create(new ChatCompactionOptions { MaxLiveMessagesBeforeCompaction = maxLive, MessagesToRetainAfterCompaction = retain }));
        var chatId = Guid.NewGuid();
        conversations.Add(new Conversation { Id = chatId, UserId = UserId, CreatedAt = DateTimeOffset.UtcNow, LastMessageAt = DateTimeOffset.UtcNow });
        return (service, conversations, chatId, usage);
    }

    /// <summary>Six live messages whose first four can be compacted with a limit of 3 live and 2 retained.</summary>
    private static void AddCompactableChat(InMemoryConversationRepository conversations, Guid chatId)
    {
        conversations.AddMessage(Message(chatId, 1, MessageRole.User, "my 100 free pb is 58.2"));
        conversations.AddMessage(Message(chatId, 2, MessageRole.Assistant, "noted"));
        conversations.AddMessage(Message(chatId, 3, MessageRole.User, "goal is sub 57"));
        conversations.AddMessage(Message(chatId, 4, MessageRole.Assistant, "got it"));
        conversations.AddMessage(Message(chatId, 5, MessageRole.User, "thanks"));
        conversations.AddMessage(Message(chatId, 6, MessageRole.Assistant, "welcome"));
    }

    private static async Task AssertNothingCompacted(InMemoryConversationRepository conversations, Guid chatId)
    {
        Assert.Empty(conversations.Summaries);
        Assert.Equal(6, (await conversations.GetLiveContextMessagesAsync(chatId, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task The_summary_call_runs_on_haiku_5_5_at_low_effort_with_room_to_think()
    {
        var (service, conversations, client, chatId) = Rig(maxLive: 3, retain: 2);
        AddCompactableChat(conversations, chatId);

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        var request = Assert.Single(client.Requests);
        Assert.Equal("claude-haiku-5-5", request.Model);
        Assert.Equal("low", request.Effort);
        Assert.Equal(4096, request.MaxTokens);
        Assert.Equal("summary", Assert.Single(conversations.Summaries).Content);
    }

    [Fact]
    public async Task A_declined_summary_compacts_nothing()
    {
        var (service, conversations, _, chatId) = Rig(maxLive: 3, retain: 2, ScriptedReply.Refuse("partial"));
        AddCompactableChat(conversations, chatId);

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        await AssertNothingCompacted(conversations, chatId);
    }

    [Fact]
    public async Task A_summary_cut_off_at_the_output_cap_compacts_nothing_but_its_usage_is_still_recorded()
    {
        var client = new StubChatClient(_ => StubChatClient.Events(
            new TextDeltaEvent("half a summ"),
            new TurnCompletedEvent("max_tokens", [], "half a summ", "[]", new ChatTokenUsage("claude-haiku-5-5", 300, 4096, 0, 0))));
        var (service, conversations, chatId, usage) = RigWith(client, maxLive: 3, retain: 2);
        AddCompactableChat(conversations, chatId);

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        await AssertNothingCompacted(conversations, chatId);
        Assert.True(Assert.Single(usage.Records).WasCompactionCall);
    }

    [Fact]
    public async Task A_failed_summary_stream_compacts_nothing()
    {
        var client = new StubChatClient(_ => StubChatClient.Events(new TextDeltaEvent("some"), new ErrorEvent("overloaded")));
        var (service, conversations, chatId, _) = RigWith(client, maxLive: 3, retain: 2);
        AddCompactableChat(conversations, chatId);

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        await AssertNothingCompacted(conversations, chatId);
    }

    [Fact]
    public async Task An_empty_summary_compacts_nothing()
    {
        var (service, conversations, _, chatId) = Rig(maxLive: 3, retain: 2, ScriptedReply.Say(""));
        AddCompactableChat(conversations, chatId);

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        await AssertNothingCompacted(conversations, chatId);
    }

    [Fact]
    public async Task The_retained_tail_starts_at_a_user_message_so_no_tool_result_is_orphaned_from_its_tool_use()
    {
        var (service, conversations, _, chatId) = Rig(maxLive: 5, retain: 3);
        conversations.AddMessage(Message(chatId, 1, MessageRole.User, "log my swim"));
        conversations.AddMessage(Message(chatId, 2, MessageRole.Assistant, "", new ToolUseContentBlock("t1", "lookup", "{}")));
        conversations.AddMessage(Message(chatId, 3, MessageRole.Tool, "[]", new ToolResultContentBlock("t1", "{}", false)));
        conversations.AddMessage(Message(chatId, 4, MessageRole.Assistant, "done"));
        conversations.AddMessage(Message(chatId, 5, MessageRole.User, "again"));
        conversations.AddMessage(Message(chatId, 6, MessageRole.Assistant, "", new ToolUseContentBlock("t2", "lookup", "{}")));
        conversations.AddMessage(Message(chatId, 7, MessageRole.Tool, "[]", new ToolResultContentBlock("t2", "{}", false)));
        conversations.AddMessage(Message(chatId, 8, MessageRole.Assistant, "ok"));
        conversations.AddMessage(Message(chatId, 9, MessageRole.User, "thanks"));
        conversations.AddMessage(Message(chatId, 10, MessageRole.Assistant, "welcome"));

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        var live = await conversations.GetLiveContextMessagesAsync(chatId, CancellationToken.None);
        Assert.Equal(MessageRole.User, live[0].Role);
        Assert.Equal(5, live[0].SequenceNumber);
        Assert.Equal(4, Assert.Single(conversations.Summaries).CoveredThroughSequenceNumber);
    }

    [Fact]
    public async Task Nothing_is_compacted_when_no_user_message_can_start_the_tail()
    {
        var (service, conversations, client, chatId) = Rig(maxLive: 3, retain: 2);
        conversations.AddMessage(Message(chatId, 1, MessageRole.User, "start"));
        conversations.AddMessage(Message(chatId, 2, MessageRole.Assistant, "", new ToolUseContentBlock("t1", "lookup", "{}")));
        conversations.AddMessage(Message(chatId, 3, MessageRole.Tool, "[]", new ToolResultContentBlock("t1", "{}", false)));
        conversations.AddMessage(Message(chatId, 4, MessageRole.Assistant, "done"));

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        Assert.Empty(conversations.Summaries);
        Assert.Empty(client.Requests);
        Assert.Equal(4, (await conversations.GetLiveContextMessagesAsync(chatId, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task The_summary_input_keeps_what_each_tool_call_was_given()
    {
        var (service, conversations, client, chatId) = Rig(maxLive: 3, retain: 2);
        conversations.AddMessage(Message(chatId, 1, MessageRole.User, "save it"));
        conversations.AddMessage(Message(chatId, 2, MessageRole.Assistant, "", new ToolUseContentBlock("t1", "save_session", """{"performedOn":"2026-09-21","course":"scy"}""")));
        conversations.AddMessage(Message(chatId, 3, MessageRole.Tool, "[]", new ToolResultContentBlock("t1", "{}", false)));
        conversations.AddMessage(Message(chatId, 4, MessageRole.Assistant, "saved"));
        conversations.AddMessage(Message(chatId, 5, MessageRole.User, "thanks"));
        conversations.AddMessage(Message(chatId, 6, MessageRole.Assistant, "welcome"));

        await service.CompactIfNeededAsync(chatId, UserId, CancellationToken.None);

        var transcript = Assert.IsType<TextContentBlock>(Assert.Single(Assert.Single(client.Requests).Messages).Content.Single()).Text;
        Assert.Contains("called save_session with {\"performedOn\":\"2026-09-21\",\"course\":\"scy\"}", transcript);
    }
}
