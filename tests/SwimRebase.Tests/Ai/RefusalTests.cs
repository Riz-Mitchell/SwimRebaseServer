using Ai.Application.Models;
using Ai.Application.Services;
using Ai.Domain.Models;
using Sessions.Application.Tools;
using Rig = SwimRebase.Tests.Ai.StopAndInterruptTests.Rig;

namespace SwimRebase.Tests.Ai;

/// <summary>A turn the model declines (<c>stop_reason: "refusal"</c>) must leave a history that later turns can still replay.</summary>
public class RefusalTests
{
    private static string OneSwim => """{"swims":[{"performedOn":"2026-12-01","course":"scm","dist":25,"stroke":"free","mode":"swim","seconds":11.2}]}""";

    [Fact]
    public async Task A_refusal_with_no_text_is_shown_and_kept_as_a_short_reply()
    {
        var rig = new Rig(ScriptedReply.Refuse());

        var events = await rig.SendAsync();

        Assert.Equal(ChatTurnLoop.RefusalReply, Assert.Single(events.OfType<AiChatTextDelta>()).Text);
        Assert.Single(events.OfType<AiChatCompleted>());
        Assert.Empty(events.OfType<AiChatError>());
        var reply = rig.History().Last();
        Assert.Equal((MessageRole.Assistant, ChatTurnLoop.RefusalReply), (reply.Role, reply.Content));
        Assert.Equal(ChatTurnLoop.RefusalReply, Assert.IsType<TextContentBlock>(Assert.Single(ChatContentJson.Deserialize(reply.RawContentJson))).Text);
    }

    [Fact]
    public async Task A_refusal_keeps_text_already_written_and_runs_no_tool_it_cut_off()
    {
        var rig = new Rig(new ScriptedReply("Logging that", (CreateTimedSwimsTool.Name, OneSwim)) { RefusalCategory = "cyber" });

        await rig.SendAsync();

        var reply = rig.History().Last();
        Assert.Equal("Logging that", reply.Content);
        Assert.IsType<TextContentBlock>(Assert.Single(ChatContentJson.Deserialize(reply.RawContentJson)));
        Assert.Empty(rig.Swims.Swims);
        Assert.Empty(rig.Results());
    }

    [Fact]
    public async Task The_next_turn_after_a_refusal_sends_no_empty_message()
    {
        var rig = new Rig(ScriptedReply.Refuse(), ScriptedReply.Say("Sure."));

        await rig.SendAsync("first");
        await rig.SendAsync("second");

        var replay = rig.Model.Requests[^1].Messages;
        Assert.All(replay, m => Assert.NotEmpty(m.Content));
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.User], replay.Select(m => m.Role));
    }

    [Fact]
    public void A_message_saved_with_no_content_is_left_out_of_the_context()
    {
        var at = DateTimeOffset.UtcNow;
        ConversationMessage Message(int sequence, MessageRole role, IReadOnlyList<ChatContentBlock> blocks) => new()
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), SequenceNumber = sequence, Role = role,
            Content = string.Empty, RawContentJson = ChatContentJson.Serialize(blocks), CreatedAt = at,
        };

        var context = ChatContextMapper.ToChatMessages(
        [
            Message(1, MessageRole.User, [new TextContentBlock("hi")]),
            Message(2, MessageRole.Assistant, []),
            Message(3, MessageRole.User, [new TextContentBlock("again")]),
        ]);

        Assert.Equal([ChatRole.User, ChatRole.User], context.Select(m => m.Role));
    }
}
