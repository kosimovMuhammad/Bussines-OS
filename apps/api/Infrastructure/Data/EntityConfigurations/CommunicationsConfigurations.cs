using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BusinessOS.Infrastructure.Data.EntityConfigurations;

public class CommunicationConfiguration : IEntityTypeConfiguration<Communication>
{
    public void Configure(EntityTypeBuilder<Communication> builder)
    {
        builder.ToTable("communications");

        builder.HasOne(cm => cm.Company)
            .WithMany(c => c.Communications)
            .HasForeignKey(cm => cm.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(cm => cm.Contact)
            .WithMany(c => c.Communications)
            .HasForeignKey(cm => cm.ContactId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(cm => cm.AttachmentsJson).HasColumnName("attachments").HasColumnType("jsonb");
        builder.Property(cm => cm.ButtonsJson).HasColumnType("jsonb");
        builder.HasIndex(cm => new { cm.CompanyId, cm.InternetMessageId });

        // Message history must never be deleted as a side effect: a conversation that still has
        // messages cannot be deleted. Conversations are ARCHIVED (IsArchived); a hard delete, if ever
        // needed, is an explicit audit-logged admin action that removes the messages first.
        // ClientNoAction (not Restrict, not NoAction): same protection against deleting a conversation directly, but the
        // check runs at the END of the statement, so deleting a whole company - which cascades to both
        // its conversations and its communications in one statement - still works regardless of the
        // order Postgres processes them (RESTRICT is immediate and would make that order-dependent).
        // EF-side it must be ClientNoAction: plain NoAction makes EF null the FK of TRACKED messages
        // when their conversation is removed, silently orphaning the history.
        // Required since MakeConversationIdRequired: every message belongs to a conversation (the CLR property
        // stays nullable only so a Communication can be built before ConversationWriter.Record attaches it).
        builder.HasOne(cm => cm.Conversation)
            .WithMany(c => c.Messages)
            .HasForeignKey(cm => cm.ConversationId)
            .IsRequired()
            .OnDelete(DeleteBehavior.ClientNoAction);

        builder.HasOne(cm => cm.SenderUser)
            .WithMany()
            .HasForeignKey(cm => cm.SenderUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne<Communication>()
            .WithMany()
            .HasForeignKey(cm => cm.ReplyToCommunicationId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne<Communication>()
            .WithMany()
            .HasForeignKey(cm => cm.ForwardedFromCommunicationId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(cm => cm.DeletedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(cm => cm.PinnedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        // Replaces the old GLOBAL unique index on ProviderMessageId: Telegram message ids are only
        // unique per chat, so uniqueness is scoped to (company, channel, conversation). Rows without
        // a provider id (notes, failed sends) and legacy rows without a conversation never conflict.
        builder.HasIndex(cm => new { cm.CompanyId, cm.Channel, cm.ConversationId, cm.ProviderMessageId })
            .IsUnique()
            .HasFilter("\"providerMessageId\" IS NOT NULL")
            .HasDatabaseName("IX_communications_provider_message_unique");
        // Plain lookup index (status/delivery webhooks find a message by provider id).
        builder.HasIndex(cm => cm.ProviderMessageId);
        // Chat history: newest first, keyset-paginated by (timestamp, id). Id is DESC as well so the
        // index matches ORDER BY timestamp DESC, id DESC exactly.
        builder.HasIndex(cm => new { cm.ConversationId, cm.Timestamp, cm.Id })
            .IsDescending(false, true, true);
        builder.HasIndex(cm => new { cm.CompanyId, cm.ContactId });
        builder.HasIndex(cm => cm.Channel);
    }
}

public class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("conversations");

        builder.HasOne(c => c.Company)
            .WithMany()
            .HasForeignKey(c => c.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        // SetNull: deleting a contact must not destroy the thread; it becomes an unlinked,
        // owner/admin-only conversation.
        builder.HasOne(c => c.Contact)
            .WithMany()
            .HasForeignKey(c => c.ContactId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(c => c.AssignedUser)
            .WithMany()
            .HasForeignKey(c => c.AssignedUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(c => c.ChannelAccountId).IsRequired();
        builder.Property(c => c.ExternalThreadId).IsRequired();
        // DB defaults so raw-SQL inserts (the backfill) that predate these columns stay valid.
        builder.Property(c => c.IsVerified).HasDefaultValue(false);
        builder.Property(c => c.IsBlocked).HasDefaultValue(false);
        builder.Property(c => c.ProfileFetchAttempts).HasDefaultValue(0);

        builder.HasIndex(c => new { c.CompanyId, c.Channel, c.ChannelAccountId, c.ExternalThreadId }).IsUnique();
        builder.HasIndex(c => new { c.CompanyId, c.LastMessageAt }).IsDescending(false, true);
        builder.HasIndex(c => c.ContactId);
        builder.HasIndex(c => c.AssignedUserId);
    }
}

public class ConversationReadStateConfiguration : IEntityTypeConfiguration<ConversationReadState>
{
    public void Configure(EntityTypeBuilder<ConversationReadState> builder)
    {
        builder.ToTable("conversation_read_states");
        builder.HasKey(r => new { r.ConversationId, r.UserId });

        builder.HasOne(r => r.Conversation)
            .WithMany()
            .HasForeignKey(r => r.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(r => r.User)
            .WithMany()
            .HasForeignKey(r => r.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(r => new { r.CompanyId, r.UserId });
    }
}

public class CommunicationEditConfiguration : IEntityTypeConfiguration<CommunicationEdit>
{
    public void Configure(EntityTypeBuilder<CommunicationEdit> builder)
    {
        builder.ToTable("communication_edits");

        builder.HasOne(e => e.Communication)
            .WithMany()
            .HasForeignKey(e => e.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(e => e.EditedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(e => e.CommunicationId);
        builder.HasIndex(e => e.CompanyId);
    }
}

public class MessageAttachmentConfiguration : IEntityTypeConfiguration<MessageAttachment>
{
    public void Configure(EntityTypeBuilder<MessageAttachment> builder)
    {
        builder.ToTable("message_attachments");

        builder.HasOne(a => a.Communication)
            .WithMany(c => c.Attachments)
            .HasForeignKey(a => a.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => a.CommunicationId);
        builder.HasIndex(a => a.CompanyId);
    }
}

public class MessageReactionConfiguration : IEntityTypeConfiguration<MessageReaction>
{
    public void Configure(EntityTypeBuilder<MessageReaction> builder)
    {
        builder.ToTable("message_reactions", t => t.HasCheckConstraint(
            "CK_message_reactions_one_reactor",
            "(\"userId\" IS NOT NULL) <> (\"externalSenderId\" IS NOT NULL)"));

        builder.HasOne(r => r.Communication)
            .WithMany(c => c.Reactions)
            .HasForeignKey(r => r.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(r => r.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // A plain composite unique index would treat NULLs as distinct, so one partial unique
        // index per reactor kind.
        builder.HasIndex(r => new { r.CommunicationId, r.UserId, r.Emoji })
            .IsUnique()
            .HasFilter("\"userId\" IS NOT NULL")
            .HasDatabaseName("IX_message_reactions_user_unique");
        builder.HasIndex(r => new { r.CommunicationId, r.ExternalSenderId, r.Emoji })
            .IsUnique()
            .HasFilter("\"externalSenderId\" IS NOT NULL")
            .HasDatabaseName("IX_message_reactions_external_unique");
        builder.HasIndex(r => r.CompanyId);
    }
}

public class MessageHiddenForUserConfiguration : IEntityTypeConfiguration<MessageHiddenForUser>
{
    public void Configure(EntityTypeBuilder<MessageHiddenForUser> builder)
    {
        builder.ToTable("message_hidden_for_users");
        builder.HasKey(h => new { h.CommunicationId, h.UserId });

        builder.HasOne(h => h.Communication)
            .WithMany()
            .HasForeignKey(h => h.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(h => h.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(h => new { h.CompanyId, h.UserId });
    }
}

public class AiSummaryConfiguration : IEntityTypeConfiguration<AiSummary>
{
    public void Configure(EntityTypeBuilder<AiSummary> builder)
    {
        builder.ToTable("ai_summaries");

        builder.HasOne(s => s.Communication)
            .WithOne(c => c.AiSummary)
            .HasForeignKey<AiSummary>(s => s.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(s => s.ActionItemsJson).HasColumnName("actionItems").HasColumnType("jsonb");
    }
}

public class MessageReportConfiguration : IEntityTypeConfiguration<MessageReport>
{
    public void Configure(EntityTypeBuilder<MessageReport> builder)
    {
        builder.ToTable("message_reports");

        builder.HasOne(r => r.Communication)
            .WithMany()
            .HasForeignKey(r => r.CommunicationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(r => r.ReporterUser)
            .WithMany()
            .HasForeignKey(r => r.ReporterUserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(r => r.Reason).IsRequired().HasMaxLength(1000);

        builder.HasIndex(r => new { r.CompanyId, r.CreatedAt });
        builder.HasIndex(r => r.CommunicationId);
    }
}

public class PendingAttachmentConfiguration : IEntityTypeConfiguration<PendingAttachment>
{
    public void Configure(EntityTypeBuilder<PendingAttachment> builder)
    {
        builder.ToTable("pending_attachments");

        builder.HasOne<Company>()
            .WithMany()
            .HasForeignKey(a => a.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(a => a.UploadedByUserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(a => a.StorageKey).IsRequired();
        builder.HasIndex(a => new { a.CompanyId, a.UploadedByUserId });
        builder.HasIndex(a => a.ExpiresAt);
    }
}

public class CallLogConfiguration : IEntityTypeConfiguration<CallLog>
{
    public void Configure(EntityTypeBuilder<CallLog> builder)
    {
        builder.ToTable("call_logs");

        builder.HasOne<Company>().WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        // A call record outlives nothing of a deleted user: removing the user removes their call history.
        builder.HasOne(c => c.CallerUser).WithMany().HasForeignKey(c => c.CallerUserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(c => c.CalleeUser).WithMany().HasForeignKey(c => c.CalleeUserId).OnDelete(DeleteBehavior.Cascade);

        builder.Property(c => c.EndReason).HasMaxLength(32);
        builder.HasIndex(c => new { c.CompanyId, c.CallerUserId, c.StartedAt });
        builder.HasIndex(c => new { c.CompanyId, c.CalleeUserId, c.StartedAt });
    }
}

public class InboundWebhookEventConfiguration : IEntityTypeConfiguration<InboundWebhookEvent>
{
    public void Configure(EntityTypeBuilder<InboundWebhookEvent> builder)
    {
        builder.ToTable("inbound_webhook_events");
        builder.Property(e => e.Provider).HasMaxLength(20);
        builder.Property(e => e.Kind).HasMaxLength(20);
        builder.Property(e => e.DedupeKey).HasMaxLength(200);

        // A provider retry of the same delivery is stored once (rows without a key are not deduplicated).
        builder.HasIndex(e => new { e.Provider, e.DedupeKey }).IsUnique().HasFilter("\"dedupeKey\" IS NOT NULL");
        // What the worker scans: due Pending rows and expired Processing leases.
        builder.HasIndex(e => new { e.Status, e.NextAttemptAt });
    }
}
