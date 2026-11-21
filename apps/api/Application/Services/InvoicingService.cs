using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Invoicing;
using BusinessOS.Application.ViewModels.Sales;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

public class InvoicingService(IAppDbContext db, INotificationService notifications, ILogger<InvoicingService> logger) : IInvoicingService
{
    public async Task<PagedResult<InvoiceDto>> ListAsync(string companyId, QueryInvoicesRequest query, CancellationToken cancellationToken = default)
    {
        var invoices = db.Invoices.Include(i => i.Contact).AsQueryable();

        if (query.Status is not null) invoices = invoices.Where(i => i.Status == query.Status);
        if (!string.IsNullOrWhiteSpace(query.ContactId)) invoices = invoices.Where(i => i.ContactId == query.ContactId);
        if (!string.IsNullOrWhiteSpace(query.DealId)) invoices = invoices.Where(i => i.DealId == query.DealId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            invoices = invoices.Where(i => i.InvoiceNumber.ToLower().Contains(term)
                || (i.Contact.FirstName + " " + (i.Contact.LastName ?? "")).ToLower().Contains(term));
        }

        var total = await invoices.CountAsync(cancellationToken);
        var page = Math.Max(query.Page, 1);
        var limit = Math.Max(query.Limit, 1);

        var items = await invoices
            .OrderByDescending(i => i.CreatedAt)
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return new PagedResult<InvoiceDto>(items.Select(ToDto).ToList(), page, limit, total);
    }

    public async Task<InvoiceSummaryDto> SummaryAsync(string companyId, string currency, int months, CancellationToken cancellationToken = default)
    {
        currency = string.IsNullOrWhiteSpace(currency) ? "TJS" : currency.Trim().ToUpperInvariant();
        months = Math.Clamp(months, 1, 24);
        var now = DateTime.UtcNow;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var rangeStart = monthStart.AddMonths(-(months - 1));

        var counts = await db.Invoices
            .GroupBy(i => i.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        // sent or late, in this currency: the unpaid rest of each
        var open = await db.Invoices
            .Where(i => i.Currency == currency && (i.Status == InvoiceStatus.Sent || i.Status == InvoiceStatus.Overdue))
            .Select(i => new { i.Status, i.DueDate, i.Amount, Paid = i.Payments.Sum(p => (decimal?)p.Amount) ?? 0 })
            .ToListAsync(cancellationToken);
        var late = open.Where(i => i.Status == InvoiceStatus.Overdue || i.DueDate < now).ToList();

        var payments = await db.Payments
            .Where(p => p.PaidAt >= rangeStart && p.Invoice.Currency == currency)
            .Select(p => new { p.PaidAt, p.Amount })
            .ToListAsync(cancellationToken);

        var byMonth = Enumerable.Range(0, months)
            .Select(n => rangeStart.AddMonths(n))
            .Select(m => new InvoiceMonthDto(m, payments.Where(p => p.PaidAt >= m && p.PaidAt < m.AddMonths(1)).Sum(p => p.Amount)))
            .ToList();

        return new InvoiceSummaryDto(
            currency,
            open.Sum(i => Math.Max(i.Amount - i.Paid, 0)),
            open.Count,
            late.Sum(i => Math.Max(i.Amount - i.Paid, 0)),
            late.Count,
            payments.Where(p => p.PaidAt >= monthStart).Sum(p => p.Amount),
            counts.Sum(c => c.Count),
            Enum.GetValues<InvoiceStatus>().ToDictionary(s => s.ToString(), s => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0),
            byMonth);
    }

    public async Task<InvoiceDetailDto> GetAsync(string companyId, string id, CancellationToken cancellationToken = default)
    {
        var invoice = await db.Invoices.Include(i => i.Contact).Include(i => i.Payments)
            .Include(i => i.Items).ThenInclude(l => l.Product)
            .SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            ?? throw new NotFoundException("Invoice not found");

        return new InvoiceDetailDto(
            invoice.Id, invoice.CompanyId, invoice.DealId, invoice.ContactId,
            $"{invoice.Contact.FirstName} {invoice.Contact.LastName}".Trim(), invoice.InvoiceNumber, invoice.Amount,
            invoice.Currency, invoice.Status.ToString(), invoice.IssueDate, invoice.DueDate, invoice.Notes,
            invoice.CreatedAt, invoice.UpdatedAt, invoice.Payments.Select(ToPaymentDto).ToList(),
            new InvoiceContactSummaryDto(invoice.Contact.Id, invoice.Contact.FirstName, invoice.Contact.LastName),
            invoice.RowVersion.ToString(),
            invoice.Items.OrderBy(l => l.SortOrder).Select(LineItems.ToDto).ToList(),
            LineItems.Totals(invoice.Items),
            invoice.ShippedAt,
            invoice.ShippedFromBranchId,
            invoice.ShippedFromBranchId is null ? null
                : await db.Branches.Where(b => b.Id == invoice.ShippedFromBranchId).Select(b => b.Name).FirstOrDefaultAsync(cancellationToken));
    }

    public async Task<InvoiceDto> CreateAsync(string companyId, CreateInvoiceRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        if (request.DealId is not null)
        {
            var dealExists = await db.Deals.AnyAsync(d => d.Id == request.DealId, cancellationToken);
            if (!dealExists) throw new NotFoundException("Deal not found");
        }

        var invoice = new Invoice
        {
            CompanyId = companyId,
            DealId = request.DealId,
            ContactId = request.ContactId,
            Amount = request.Amount,
            Currency = request.Currency ?? "TJS",
            DueDate = request.DueDate,
            Notes = request.Notes,
        };

        if (request.Items is { Count: > 0 })
        {
            var items = await LineItems.BuildAsync<InvoiceLineItem>(db, companyId, request.Items, cancellationToken);
            foreach (var item in items) invoice.Items.Add(item);
            invoice.Amount = LineItems.Totals(items).Total;
        }

        return await InsertAsync(companyId, invoice, contact, cancellationToken);
    }

    /// <summary>
    /// An invoice for a deal's client with a copy of the deal's goods (so editing the deal later does not change
    /// an invoice already sent). A deal without goods gets one row for its whole value.
    /// </summary>
    public async Task<InvoiceDto> CreateFromDealAsync(string companyId, string dealId, CreateInvoiceFromDealRequest request, CancellationToken cancellationToken = default)
    {
        var deal = await db.Deals.Include(d => d.Contact).Include(d => d.ProductRows).ThenInclude(r => r.Product)
            .SingleOrDefaultAsync(d => d.Id == dealId, cancellationToken)
            ?? throw new NotFoundException("Deal not found");

        var invoice = new Invoice
        {
            CompanyId = companyId,
            DealId = deal.Id,
            ContactId = deal.ContactId,
            Currency = deal.Currency,
            DueDate = request.DueDate ?? DateTime.UtcNow.Date.AddDays(7),
            Notes = request.Notes,
        };

        if (deal.ProductRows.Count > 0)
        {
            foreach (var row in deal.ProductRows.OrderBy(r => r.SortOrder)) invoice.Items.Add(LineItems.CopyTo<InvoiceLineItem>(row));
        }
        else
        {
            if (deal.Value <= 0) throw new CodedAppException("deal_has_no_value", "The deal has no goods and no value to invoice");
            invoice.Items.Add(new InvoiceLineItem { Name = deal.Title, Quantity = 1, UnitPrice = deal.Value });
        }
        invoice.Amount = LineItems.Totals(invoice.Items).Total;

        return await InsertAsync(companyId, invoice, deal.Contact, cancellationToken);
    }

    private async Task<InvoiceDto> InsertAsync(string companyId, Invoice invoice, Contact contact, CancellationToken cancellationToken)
    {

        const int maxAttempts = 10;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            invoice.InvoiceNumber = await NextInvoiceNumberAsync(companyId, cancellationToken);
            db.Invoices.Add(invoice);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                invoice.Contact = contact;
                return ToDto(invoice);
            }
            catch (DbUpdateException) when (attempt < maxAttempts - 1)
            {
                db.Invoices.Remove(invoice);
            }
        }

        throw new ConflictException("Could not generate a unique invoice number");
    }

    public async Task<InvoiceDto> UpdateAsync(string companyId, string id, UpdateInvoiceRequest request, CancellationToken cancellationToken = default)
    {
        var invoice = await db.Invoices.Include(i => i.Contact).SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            ?? throw new NotFoundException("Invoice not found");
        ConcurrencyGuard.Expect(db, invoice, request.RowVersion);

        if (request.DealId is not null)
        {
            var dealExists = await db.Deals.AnyAsync(d => d.Id == request.DealId, cancellationToken);
            if (!dealExists) throw new NotFoundException("Deal not found");
            invoice.DealId = request.DealId;
        }

        if (request.ContactId is not null)
        {
            var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId, cancellationToken)
                ?? throw new NotFoundException("Contact not found");
            invoice.ContactId = request.ContactId;
            invoice.Contact = contact;
        }

        // loaded either way: an invoice with rows keeps its amount equal to their total
        var existing = await db.InvoiceLineItems.Include(l => l.Product).Where(l => l.InvoiceId == invoice.Id).ToListAsync(cancellationToken);
        invoice.Items = existing;
        if (request.Items is not null)
        {
            db.InvoiceLineItems.RemoveRange(invoice.Items);
            invoice.Items.Clear();
            var items = await LineItems.BuildAsync<InvoiceLineItem>(db, companyId, request.Items, cancellationToken);
            foreach (var item in items) invoice.Items.Add(item);
        }

        if (invoice.Items.Count > 0) invoice.Amount = LineItems.Totals(invoice.Items).Total;
        else if (request.Amount is not null) invoice.Amount = request.Amount.Value;
        if (request.Currency is not null) invoice.Currency = request.Currency;
        if (request.DueDate is not null) invoice.DueDate = request.DueDate.Value;
        if (request.Notes is not null) invoice.Notes = request.Notes;

        await db.SaveChangesAsync(cancellationToken);
        return ToDto(invoice);
    }

    public async Task<InvoiceDto> UpdateStatusAsync(string companyId, string id, UpdateInvoiceStatusRequest request, CancellationToken cancellationToken = default)
    {
        var invoice = await db.Invoices.Include(i => i.Contact).SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            ?? throw new NotFoundException("Invoice not found");

        invoice.Status = request.Status;
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(invoice);
    }

    public async Task RemoveAsync(string companyId, string id, CancellationToken cancellationToken = default)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            ?? throw new NotFoundException("Invoice not found");

        if (invoice.Status != InvoiceStatus.Draft)
        {
            throw new ConflictException("Only draft invoices can be deleted");
        }

        db.Invoices.Remove(invoice);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PaymentDto>> ListPaymentsAsync(string companyId, string invoiceId, CancellationToken cancellationToken = default)
    {
        var exists = await db.Invoices.AnyAsync(i => i.Id == invoiceId, cancellationToken);
        if (!exists) throw new NotFoundException("Invoice not found");

        var payments = await db.Payments.Where(p => p.InvoiceId == invoiceId).OrderByDescending(p => p.PaidAt).ToListAsync(cancellationToken);
        return payments.Select(ToPaymentDto).ToList();
    }

    public async Task<PaymentDto> AddPaymentAsync(string companyId, string invoiceId, CreatePaymentRequest request, CancellationToken cancellationToken = default)
    {
        var invoice = await db.Invoices.Include(i => i.Payments).SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken)
            ?? throw new NotFoundException("Invoice not found");

        var payment = new Payment
        {
            CompanyId = companyId,
            InvoiceId = invoiceId,
            Amount = request.Amount,
            Method = request.Method,
            PaidAt = request.PaidAt ?? DateTime.UtcNow,
            Notes = request.Notes,
        };

        db.Payments.Add(payment);

        var totalPaid = invoice.Payments.Sum(p => p.Amount) + request.Amount;
        if (totalPaid >= invoice.Amount)
        {
            invoice.Status = InvoiceStatus.Paid;
        }

        await db.SaveChangesAsync(cancellationToken);

        // No owner field on Invoice itself - the notification target is resolved via the
        // linked Deal's owner. Invoices with no linked Deal (or a Deal with no owner) have no
        // natural recipient, so the notification is skipped rather than guessing one.
        if (invoice.DealId is not null)
        {
            var deal = await db.Deals.SingleOrDefaultAsync(d => d.Id == invoice.DealId, cancellationToken);
            if (deal?.OwnerId is not null)
            {
                await notifications.NotifyAsync(companyId, deal.OwnerId, NotificationType.PaymentReceived,
                    "Payment received", $"A payment of {request.Amount} {invoice.Currency} was received for invoice {invoice.InvoiceNumber}",
                    "Invoice", invoice.Id, cancellationToken);
            }
            else
            {
                logger.LogDebug("Skipping PaymentReceived notification for invoice {InvoiceId} - linked deal has no owner", invoiceId);
            }
        }
        else
        {
            logger.LogDebug("Skipping PaymentReceived notification for invoice {InvoiceId} - not linked to a deal", invoiceId);
        }

        return ToPaymentDto(payment);
    }

    private async Task<string> NextInvoiceNumberAsync(string companyId, CancellationToken cancellationToken)
    {
        var count = await db.Invoices.CountAsync(i => i.CompanyId == companyId, cancellationToken);
        return $"INV-{(count + 1):D4}";
    }

    private static PaymentDto ToPaymentDto(Payment p) => new(p.Id, p.InvoiceId, p.Amount, p.Method.ToString(), p.PaidAt, p.Notes);

    private static InvoiceDto ToDto(Invoice i) => new(
        i.Id, i.CompanyId, i.DealId, i.ContactId, $"{i.Contact.FirstName} {i.Contact.LastName}".Trim(),
        i.InvoiceNumber, i.Amount, i.Currency, i.Status.ToString(), i.IssueDate, i.DueDate, i.Notes, i.CreatedAt, i.UpdatedAt, i.RowVersion.ToString());
}
