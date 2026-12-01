namespace Ai.Domain.Models;

/// <summary>
/// An id a client gave one of its messages, stored with that message. The same id arriving again is the same message sent twice (a retry
/// after a lost connection, say), and is not run again.
/// </summary>
public class AiClientMessage
{
    /// <summary>FK to <see cref="AiUser"/>; ids are only unique per user.</summary>
    public Guid UserId { get; set; }

    public Guid ClientMessageId { get; set; }

    public Guid ConversationId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
