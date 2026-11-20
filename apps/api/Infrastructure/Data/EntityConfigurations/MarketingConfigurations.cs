using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BusinessOS.Infrastructure.Data.EntityConfigurations;

public class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> builder)
    {
        builder.ToTable("campaigns");
        builder.HasOne(c => c.Company).WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(c => c.CreatedBy).WithMany().HasForeignKey(c => c.CreatedById).OnDelete(DeleteBehavior.Restrict);
        builder.Property(c => c.Name).HasMaxLength(200);
        builder.Property(c => c.Subject).HasMaxLength(300);
        builder.Property(c => c.Text).HasMaxLength(4000);
        builder.Property(c => c.AudienceJson).HasColumnName("audience").HasColumnType("jsonb");
        builder.HasIndex(c => new { c.CompanyId, c.CreatedAt });
    }
}

public class CampaignRecipientConfiguration : IEntityTypeConfiguration<CampaignRecipient>
{
    public void Configure(EntityTypeBuilder<CampaignRecipient> builder)
    {
        builder.ToTable("campaign_recipients");
        builder.HasOne(r => r.Campaign).WithMany(c => c.Recipients).HasForeignKey(r => r.CampaignId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(r => r.ContactName).HasMaxLength(300);
        builder.Property(r => r.Error).HasMaxLength(100);
        builder.HasIndex(r => new { r.CampaignId, r.Status });
    }
}

public class WebFormConfiguration : IEntityTypeConfiguration<WebForm>
{
    public void Configure(EntityTypeBuilder<WebForm> builder)
    {
        builder.ToTable("web_forms");
        builder.HasOne(f => f.Company).WithMany().HasForeignKey(f => f.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(f => f.Name).HasMaxLength(200);
        builder.Property(f => f.PublicKey).HasMaxLength(40);
        builder.Property(f => f.Title).HasMaxLength(200);
        builder.Property(f => f.Description).HasMaxLength(1000);
        builder.Property(f => f.ButtonText).HasMaxLength(60);
        builder.Property(f => f.SuccessMessage).HasMaxLength(500);
        builder.Property(f => f.Tag).HasMaxLength(50);
        builder.Property(f => f.Color).HasMaxLength(9);
        builder.HasIndex(f => f.PublicKey).IsUnique();
        builder.HasIndex(f => f.CompanyId);
    }
}
