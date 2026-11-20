using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BusinessOS.Infrastructure.Data.EntityConfigurations;

public class ContactConfiguration : IEntityTypeConfiguration<Contact>
{
    public void Configure(EntityTypeBuilder<Contact> builder)
    {
        builder.ToTable("contacts");

        builder.HasOne(c => c.Company)
            .WithMany(co => co.Contacts)
            .HasForeignKey(c => c.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(c => c.Owner)
            .WithMany(u => u.OwnedContacts)
            .HasForeignKey(c => c.OwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(c => c.Branch)
            .WithMany()
            .HasForeignKey(c => c.BranchId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(c => c.CompanyId);
        builder.HasIndex(c => c.Phone);
        builder.HasIndex(c => c.Email);
        builder.HasIndex(c => c.BranchId);

        builder.HasOne(c => c.ClientCompany)
            .WithMany(cc => cc.Contacts)
            .HasForeignKey(c => c.ClientCompanyId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(c => c.ClientCompanyId);
    }
}

public class ClientCompanyConfiguration : IEntityTypeConfiguration<ClientCompany>
{
    public void Configure(EntityTypeBuilder<ClientCompany> builder)
    {
        builder.ToTable("client_companies");
        builder.HasOne(c => c.Company).WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(c => c.Owner).WithMany().HasForeignKey(c => c.OwnerId).OnDelete(DeleteBehavior.SetNull);
        builder.Property(c => c.Name).HasMaxLength(200);
        builder.Property(c => c.NormalizedName).HasMaxLength(200);
        builder.Property(c => c.TaxId).HasMaxLength(30);
        builder.Property(c => c.Phone).HasMaxLength(40);
        builder.Property(c => c.Email).HasMaxLength(200);
        builder.Property(c => c.Address).HasMaxLength(400);
        builder.Property(c => c.Industry).HasMaxLength(100);
        builder.HasIndex(c => new { c.CompanyId, c.NormalizedName }).IsUnique();
    }
}

public class DealConfiguration : IEntityTypeConfiguration<Deal>
{
    public void Configure(EntityTypeBuilder<Deal> builder)
    {
        builder.ToTable("deals");

        builder.HasOne(d => d.Company)
            .WithMany(c => c.Deals)
            .HasForeignKey(d => d.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        // Restrict, not Cascade - deleting a Contact must not silently wipe out its deals.
        builder.HasOne(d => d.Contact)
            .WithMany(c => c.Deals)
            .HasForeignKey(d => d.ContactId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(d => d.Owner)
            .WithMany(u => u.OwnedDeals)
            .HasForeignKey(d => d.OwnerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(d => d.Value).HasColumnType("numeric");

        // Restrict: a stage/pipeline that still holds deals must be emptied first (the service moves them).
        builder.HasOne(d => d.Pipeline)
            .WithMany()
            .HasForeignKey(d => d.PipelineId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(d => d.PipelineStage)
            .WithMany()
            .HasForeignKey(d => d.StageId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(d => d.CompanyId);
        builder.HasIndex(d => d.Stage);
        builder.HasIndex(d => d.PipelineId);
        builder.HasIndex(d => d.StageId);
    }
}

public class PipelineConfiguration : IEntityTypeConfiguration<Pipeline>
{
    public void Configure(EntityTypeBuilder<Pipeline> builder)
    {
        builder.ToTable("pipelines");
        builder.Property(p => p.Name).HasMaxLength(100);
        builder.HasOne(p => p.Company).WithMany(c => c.Pipelines).HasForeignKey(p => p.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(p => p.CompanyId);
    }
}

public class PipelineStageConfiguration : IEntityTypeConfiguration<PipelineStage>
{
    public void Configure(EntityTypeBuilder<PipelineStage> builder)
    {
        builder.ToTable("pipeline_stages");
        builder.Property(s => s.Name).HasMaxLength(100);
        builder.Property(s => s.Color).HasMaxLength(20);
        builder.HasOne(s => s.Pipeline).WithMany(p => p.Stages).HasForeignKey(s => s.PipelineId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(s => s.CompanyId);
        builder.HasIndex(s => new { s.PipelineId, s.Order });
    }
}

public class DealStageHistoryConfiguration : IEntityTypeConfiguration<DealStageHistory>
{
    public void Configure(EntityTypeBuilder<DealStageHistory> builder)
    {
        builder.ToTable("deal_stage_history");
        builder.HasOne(h => h.Deal).WithMany(d => d.StageHistory).HasForeignKey(h => h.DealId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(h => h.ChangedBy).WithMany().HasForeignKey(h => h.ChangedById).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(h => new { h.DealId, h.ChangedAt });
        builder.HasIndex(h => h.CompanyId);
    }
}

public class TaskItemConfiguration : IEntityTypeConfiguration<TaskItem>
{
    public void Configure(EntityTypeBuilder<TaskItem> builder)
    {
        builder.ToTable("tasks");

        builder.HasOne(t => t.Company)
            .WithMany(c => c.Tasks)
            .HasForeignKey(t => t.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(t => t.Assignee)
            .WithMany(u => u.AssignedTasks)
            .HasForeignKey(t => t.AssignedTo)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(t => t.Deal)
            .WithMany(d => d.Tasks)
            .HasForeignKey(t => t.DealId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(t => t.Contact)
            .WithMany(c => c.Tasks)
            .HasForeignKey(t => t.ContactId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(t => t.CompanyId);
        builder.HasIndex(t => t.AssignedTo);
    }
}

public class TimeEntryConfiguration : IEntityTypeConfiguration<TimeEntry>
{
    public void Configure(EntityTypeBuilder<TimeEntry> builder)
    {
        builder.ToTable("time_entries");

        builder.HasOne(te => te.Company)
            .WithMany(c => c.TimeEntries)
            .HasForeignKey(te => te.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(te => te.Task)
            .WithMany(t => t.TimeEntries)
            .HasForeignKey(te => te.TaskId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(te => te.User)
            .WithMany(u => u.TimeEntries)
            .HasForeignKey(te => te.UserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(te => te.TaskId);
        builder.HasIndex(te => te.UserId);
        builder.HasIndex(te => te.CompanyId);
    }
}
