using Ai.Domain.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ai.Infrastructure.Configurations;

public sealed class AiClientMessageConfiguration : IEntityTypeConfiguration<AiClientMessage>
{
    public void Configure(EntityTypeBuilder<AiClientMessage> builder)
    {
        builder.ToTable("ai_client_messages");
        // The key is what stops one message being run twice, even when two copies arrive at once.
        builder.HasKey(m => new { m.UserId, m.ClientMessageId });
        builder.Property(m => m.ConversationId).IsRequired();
        builder.Property(m => m.CreatedAt).IsRequired();

        // Erased with the account.
        builder.HasOne<AiUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
