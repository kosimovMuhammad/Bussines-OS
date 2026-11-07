using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BusinessOS.Infrastructure.Data.EntityConfigurations;

public class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications");

        builder.HasOne(n => n.Company)
            .WithMany(c => c.Notifications)
            .HasForeignKey(n => n.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(n => n.User)
            .WithMany(u => u.Notifications)
            .HasForeignKey(n => n.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(n => new { n.CompanyId, n.UserId, n.IsRead, n.CreatedAt });

        // At most ONE unread notification per (user, conversation): the grouping rule, enforced by the database so two
        // concurrent inbound messages cannot both insert (the loser re-reads and updates the winner's row).
        builder.HasIndex(n => new { n.UserId, n.RelatedEntityType, n.RelatedEntityId })
            .IsUnique()
            .HasFilter("\"isRead\" = false AND \"relatedEntityType\" = 'conversation'");

        // Lookup by what the notification points at (mark-read on opening a conversation, call resolution).
        builder.HasIndex(n => new { n.UserId, n.RelatedEntityId });
    }
}

public class NotificationPreferenceConfiguration : IEntityTypeConfiguration<NotificationPreference>
{
    public void Configure(EntityTypeBuilder<NotificationPreference> builder)
    {
        builder.ToTable("notification_preferences");

        // No inverse collections - sparse override rows are always looked up
        // directly by UserId, never navigated from Company or User.
        builder.HasOne(p => p.Company)
            .WithMany()
            .HasForeignKey(p => p.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(p => p.User)
            .WithMany()
            .HasForeignKey(p => p.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(p => new { p.UserId, p.Type, p.Channel }).IsUnique();
    }
}
