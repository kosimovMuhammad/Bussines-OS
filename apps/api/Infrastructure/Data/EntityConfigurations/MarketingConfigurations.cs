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

public class BookingPageConfiguration : IEntityTypeConfiguration<BookingPage>
{
    public void Configure(EntityTypeBuilder<BookingPage> builder)
    {
        builder.ToTable("booking_pages");
        builder.HasOne(p => p.Company).WithMany().HasForeignKey(p => p.CompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(p => p.Name).HasMaxLength(200);
        builder.Property(p => p.PublicKey).HasMaxLength(40);
        builder.Property(p => p.Title).HasMaxLength(200);
        builder.Property(p => p.Description).HasMaxLength(1000);
        builder.Property(p => p.Location).HasMaxLength(300);
        builder.Property(p => p.Color).HasMaxLength(9);
        builder.Property(p => p.Tag).HasMaxLength(50);
        builder.HasIndex(p => p.PublicKey).IsUnique();
        builder.HasIndex(p => p.CompanyId);
    }
}

public class BookingServiceConfiguration : IEntityTypeConfiguration<BookingService>
{
    public void Configure(EntityTypeBuilder<BookingService> builder)
    {
        builder.ToTable("booking_services");
        builder.HasOne(s => s.BookingPage).WithMany(p => p.Services).HasForeignKey(s => s.BookingPageId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(s => s.Name).HasMaxLength(200);
        builder.Property(s => s.Price).HasPrecision(18, 2);
    }
}
