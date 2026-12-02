using Ai.Application.Interfaces;
using Ai.Application.Models;
using Ai.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Ai.Infrastructure.Repositories;

/// <summary>Pure query/tracking against <see cref="AiDbContext"/> - no SaveChanges, no transactions.</summary>
public sealed class ConversationRepository(AiDbContext db) : IConversationRepository
{
    public async Task<Conversation?> FindAsync(Guid userId, Guid conversationId, CancellationToken cancellationToken)
    {
        var conversation = await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken);
        return conversation is null || conversation.UserId != userId ? null : conversation;
    }

    public async Task<Conversation?> FindChildAsync(Guid userId, Guid parentToolExecutionRequestId, CancellationToken cancellationToken) =>
        await db.Conversations.FirstOrDefaultAsync(
            c => c.UserId == userId && c.ParentToolExecutionRequestId == parentToolExecutionRequestId, cancellationToken);

    public async Task<IReadOnlyList<Conversation>> ListForUserAsync(
        Guid userId, ConversationSortBy sortBy, bool descending, bool includeArchived, CancellationToken cancellationToken)
    {
        var query = db.Conversations.Where(c => c.UserId == userId && c.Kind == ConversationKinds.Chat);
        if (!includeArchived)
        {
            query = query.Where(c => !c.IsArchived);
        }

        IOrderedQueryable<Conversation> ordered = (sortBy, descending) switch
        {
            (ConversationSortBy.CreatedAt, true) => query.OrderByDescending(c => c.CreatedAt),
            (ConversationSortBy.CreatedAt, false) => query.OrderBy(c => c.CreatedAt),
            (ConversationSortBy.LastMessageAt, true) => query.OrderByDescending(c => c.LastMessageAt),
            (ConversationSortBy.LastMessageAt, false) => query.OrderBy(c => c.LastMessageAt),
            _ => query.OrderByDescending(c => c.LastMessageAt),
        };

        return await ordered.ToListAsync(cancellationToken);
    }

    public async Task<Guid?> FindRootChatIdAsync(Guid userId, Guid conversationId, CancellationToken cancellationToken)
    {
        var id = conversationId;
        // Bounded so a broken link can never loop; sub-agents are nested one level deep today.
        for (var depth = 0; depth < 8; depth++)
        {
            var current = await db.Conversations
                .Where(c => c.Id == id && c.UserId == userId)
                .Select(c => new { c.ParentToolExecutionRequestId })
                .FirstOrDefaultAsync(cancellationToken);
            if (current is null)
            {
                return null;
            }

            if (current.ParentToolExecutionRequestId is not { } parentRequestId)
            {
                return id;
            }

            var parentConversationId = await db.ToolExecutionRequests
                .Where(t => t.Id == parentRequestId && t.UserId == userId)
                .Select(t => (Guid?)t.ConversationId)
                .FirstOrDefaultAsync(cancellationToken);
            if (parentConversationId is not { } next)
            {
                return null;
            }

            id = next;
        }

        return null;
    }

    public void Add(Conversation conversation) => db.Conversations.Add(conversation);

    // Untracked, so it asks the database: after losing a race to save the same id, the context still holds this request's own copy.
    public async Task<AiClientMessage?> FindClientMessageAsync(Guid userId, Guid clientMessageId, CancellationToken cancellationToken) =>
        await db.ClientMessages.AsNoTracking().FirstOrDefaultAsync(m => m.UserId == userId && m.ClientMessageId == clientMessageId, cancellationToken);

    public void AddClientMessage(AiClientMessage clientMessage) => db.ClientMessages.Add(clientMessage);

    public async Task<IReadOnlyList<Guid>> GetConversationTreeIdsAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var allConversationIds = new HashSet<Guid> { conversationId };
        var frontier = new List<Guid> { conversationId };

        while (frontier.Count > 0)
        {
            var toolExecutionRequestIds = await db.ToolExecutionRequests
                .Where(t => frontier.Contains(t.ConversationId))
                .Select(t => t.Id)
                .ToListAsync(cancellationToken);

            if (toolExecutionRequestIds.Count == 0) break;

            var childIds = await db.Conversations
                .Where(c => c.ParentToolExecutionRequestId != null
                    && toolExecutionRequestIds.Contains(c.ParentToolExecutionRequestId!.Value)
                    && !allConversationIds.Contains(c.Id))
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);

            if (childIds.Count == 0) break;

            allConversationIds.UnionWith(childIds);
            frontier = childIds;
        }

        return allConversationIds.ToList();
    }

    public async Task<IReadOnlyList<ConversationMessage>> GetLiveContextMessagesAsync(
        Guid conversationId, CancellationToken cancellationToken) =>
        await db.ConversationMessages
            .Where(m => m.ConversationId == conversationId && !m.IsCompacted)
            .OrderBy(m => m.SequenceNumber)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ConversationMessage>> GetMessagesPageAsync(
        Guid conversationId, int? beforeSequenceNumber, int limit, CancellationToken cancellationToken) =>
        await db.ConversationMessages
            .AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .Where(m => beforeSequenceNumber == null || m.SequenceNumber < beforeSequenceNumber)
            .OrderByDescending(m => m.SequenceNumber)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

    public async Task<ConversationSummary?> GetLatestSummaryAsync(Guid conversationId, CancellationToken cancellationToken) =>
        await db.ConversationSummaries
            .Where(s => s.ConversationId == conversationId)
            .OrderByDescending(s => s.CoveredThroughSequenceNumber)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<int> GetNextSequenceNumberAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        // Fine for a single writer per conversation (the orchestrator only ever runs one turn at a
        // time for a given conversation). Not safe under concurrent writers - switch to a DB
        // sequence or a serializable transaction if that ever becomes a requirement.
        var maxSequence = await db.ConversationMessages
            .Where(m => m.ConversationId == conversationId)
            .Select(m => (int?)m.SequenceNumber)
            .MaxAsync(cancellationToken);

        return (maxSequence ?? 0) + 1;
    }

    public void AddMessage(ConversationMessage message) => db.ConversationMessages.Add(message);

    public void AddSummary(ConversationSummary summary) => db.ConversationSummaries.Add(summary);

    public Task MarkMessagesCompactedAsync(IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken) =>
        db.ConversationMessages
            .Where(m => messageIds.Contains(m.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.IsCompacted, true), cancellationToken);

    public Task TouchLastMessageAtAsync(Guid conversationId, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.LastMessageAt, at), cancellationToken);

    public Task ArchiveAsync(IReadOnlyList<Guid> conversationIds, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Conversations
            .Where(c => conversationIds.Contains(c.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.IsArchived, true)
                .SetProperty(c => c.ArchivedAt, at), cancellationToken);

    public Task UnarchiveAsync(Guid conversationId, CancellationToken cancellationToken) =>
        db.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.IsArchived, false)
                .SetProperty(c => c.ArchivedAt, (DateTimeOffset?)null), cancellationToken);
}
