using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BusinessOS.Infrastructure.Data.EntityConfigurations;

public class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
{
    public void Configure(EntityTypeBuilder<Invoice> builder)
    {
        builder.ToTable("invoices");

        builder.HasOne(i => i.Company)
            .WithMany(c => c.Invoices)
            .HasForeignKey(i => i.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(i => i.Deal)
            .WithMany(d => d.Invoices)
            .HasForeignKey(i => i.DealId)
            .OnDelete(DeleteBehavior.SetNull);

        // Restrict, not Cascade - deleting a Contact must not silently wipe out its invoices/payments.
        builder.HasOne(i => i.Contact)
            .WithMany(c => c.Invoices)
            .HasForeignKey(i => i.ContactId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(i => i.Amount).HasColumnType("numeric");

        builder.HasIndex(i => new { i.CompanyId, i.InvoiceNumber }).IsUnique();
        builder.HasIndex(i => i.CompanyId);
        builder.HasIndex(i => i.Status);
        builder.HasIndex(i => i.ContactId);
        builder.HasIndex(i => i.DealId);
    }
}

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("payments");

        builder.HasOne(p => p.Company)
            .WithMany(c => c.Payments)
            .HasForeignKey(p => p.CompanyId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(p => p.Invoice)
            .WithMany(i => i.Payments)
            .HasForeignKey(p => p.InvoiceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(p => p.Amount).HasColumnType("numeric");

        builder.HasIndex(p => p.InvoiceId);
        builder.HasIndex(p => p.CompanyId);
    }
}

public class InvoiceLineItemConfiguration : IEntityTypeConfiguration<InvoiceLineItem>
{
    public void Configure(EntityTypeBuilder<InvoiceLineItem> builder)
    {
        builder.ToTable("invoice_line_items");
        builder.HasOne(l => l.Invoice).WithMany(i => i.Items).HasForeignKey(l => l.InvoiceId).OnDelete(DeleteBehavior.Cascade);
        // SetNull: archiving/deleting a catalogue product keeps the sold row with its copied name and price
        builder.HasOne(l => l.Product).WithMany().HasForeignKey(l => l.ProductId).OnDelete(DeleteBehavior.SetNull);
        LineItemColumns.Apply(builder);
        builder.HasIndex(l => l.InvoiceId);
    }
}

public class DealProductRowConfiguration : IEntityTypeConfiguration<DealProductRow>
{
    public void Configure(EntityTypeBuilder<DealProductRow> builder)
    {
        builder.ToTable("deal_product_rows");
        builder.HasOne(l => l.Deal).WithMany(d => d.ProductRows).HasForeignKey(l => l.DealId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(l => l.Product).WithMany().HasForeignKey(l => l.ProductId).OnDelete(DeleteBehavior.SetNull);
        LineItemColumns.Apply(builder);
        builder.HasIndex(l => l.DealId);
    }
}

internal static class LineItemColumns
{
    public static void Apply<T>(EntityTypeBuilder<T> builder) where T : LineItemBase
    {
        builder.Property(l => l.Name).HasMaxLength(300);
        builder.Property(l => l.Unit).HasMaxLength(20);
        builder.Property(l => l.Quantity).HasColumnType("numeric");
        builder.Property(l => l.UnitPrice).HasColumnType("numeric");
        builder.Property(l => l.DiscountPercent).HasColumnType("numeric");
        builder.Property(l => l.TaxPercent).HasColumnType("numeric");
    }
}
