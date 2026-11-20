using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Analytics;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Who and what brings the money (ABC analysis) and which buyers have gone quiet (lost / sleeping clients).
///
/// A "purchase" is money actually received: every payment on an invoice, dated when it was paid. Deals won without
/// any invoice count too (their value, on the day they were won), so a company that does not issue invoices still
/// sees its clients. A client is the client company when the contact belongs to one (its people are summed), else
/// the contact. Products come from invoice lines (billed, not cancelled or draft) and the goods of won deals that
/// were never invoiced. Money is summed in memory.
/// </summary>
public class ClientAnalyticsService(IAppDbContext db, TimeProvider clock)
{
    public const int DefaultLostDays = 90;
    private const decimal ClassA = 80m;
    private const decimal ClassB = 95m;

    private sealed record Purchase(string ContactId, decimal Amount, DateTime At, string Ref);

    private sealed record ClientKey(string Kind, string Id);

    // ---- ABC: clients ----

    public async Task<AbcReportDto> AbcClientsAsync(string companyId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var (start, end, fromUtc, toUtc, zone) = await PeriodAsync(companyId, from, to, ct);
        var purchases = (await PurchasesAsync(companyId, ct)).Where(p => p.At >= fromUtc && p.At < toUtc).ToList();
        var contacts = await ContactsAsync(purchases.Select(p => p.ContactId), ct);

        var rows = purchases
            .GroupBy(p => KeyOf(contacts, p.ContactId))
            .Select(g => (Key: g.Key, Name: NameOf(contacts, g.Key, g.Select(p => p.ContactId)), Revenue: g.Sum(p => p.Amount),
                Purchases: g.Select(p => p.Ref).Distinct().Count(), Last: g.Max(p => p.At)))
            .Where(r => r.Revenue > 0)
            .ToList();

        return Classify(start, end, await CurrencyAsync(companyId, ct),
            rows.Select(r => (r.Key.Kind, (string?)r.Key.Id, r.Name, r.Revenue, r.Purchases, (decimal?)null, (DateTime?)r.Last)).ToList());
    }

    // ---- ABC: products ----

    public async Task<AbcReportDto> AbcProductsAsync(string companyId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var (start, end, fromUtc, toUtc, _) = await PeriodAsync(companyId, from, to, ct);
        var invoiceLines = await db.InvoiceLineItems
            .Where(l => l.Invoice.CompanyId == companyId && l.Invoice.IssueDate >= fromUtc && l.Invoice.IssueDate < toUtc
                && l.Invoice.Status != InvoiceStatus.Draft && l.Invoice.Status != InvoiceStatus.Cancelled)
            .Select(l => new { Line = (LineItemBase)l, Ref = "inv:" + l.InvoiceId, At = l.Invoice.IssueDate, ProductName = l.Product != null ? l.Product.Name : null })
            .ToListAsync(ct);

        // Same rule as for clients: goods on a won deal that was never invoiced were still sold, on the day it was won.
        var wonStageIds = await db.PipelineStages.Where(s => s.Type == PipelineStageType.Won).Select(s => s.Id).ToListAsync(ct);
        var dealLines = (await db.DealProductRows
                .Where(r => r.Deal.CompanyId == companyId && !r.Deal.IsArchived && r.Deal.StageId != null && wonStageIds.Contains(r.Deal.StageId)
                    && !db.Invoices.Any(i => i.DealId == r.DealId))
                .Select(r => new
                {
                    Line = (LineItemBase)r,
                    Ref = "deal:" + r.DealId,
                    At = db.DealStageHistory.Where(h => h.DealId == r.DealId && wonStageIds.Contains(h.ToStageId)).Max(h => (DateTime?)h.ChangedAt) ?? r.Deal.UpdatedAt,
                    ProductName = r.Product != null ? r.Product.Name : null,
                })
                .ToListAsync(ct))
            .Where(x => x.At >= fromUtc && x.At < toUtc);
        var lines = invoiceLines.Concat(dealLines).ToList();

        var rows = lines
            .GroupBy(x => x.Line.ProductId ?? "name:" + x.Line.Name.Trim().ToLowerInvariant())
            .Select(g =>
            {
                var first = g.First();
                return (Kind: "product", Id: first.Line.ProductId, Name: first.ProductName ?? first.Line.Name,
                    Revenue: g.Sum(x => LineItems.Row(x.Line).Total), Purchases: g.Select(x => x.Ref).Distinct().Count(),
                    Quantity: (decimal?)g.Sum(x => x.Line.Quantity), Last: (DateTime?)g.Max(x => x.At));
            })
            .Where(r => r.Revenue > 0)
            .ToList();

        return Classify(start, end, await CurrencyAsync(companyId, ct), rows.Select(r => (r.Kind, r.Id, r.Name, r.Revenue, r.Purchases, r.Quantity, r.Last)).ToList());
    }

    // ---- lost and sleeping clients ----

    public async Task<LostClientsDto> LostClientsAsync(string companyId, int? minDays, CancellationToken ct = default)
    {
        var threshold = minDays is >= 7 and <= 730 ? minDays.Value : DefaultLostDays;
        var now = clock.GetUtcNow().UtcDateTime;
        var purchases = await PurchasesAsync(companyId, ct);
        var contacts = await ContactsAsync(purchases.Select(p => p.ContactId), ct);

        // Someone already working the client (an open deal) means it is not lost.
        var contactIds = contacts.Keys.ToList();
        var openStageIds = await db.PipelineStages.Where(s => s.Type == PipelineStageType.Open).Select(s => s.Id).ToListAsync(ct);
        var withOpenDeal = (await db.Deals
            .Where(d => !d.IsArchived && contactIds.Contains(d.ContactId) && d.StageId != null && openStageIds.Contains(d.StageId))
            .Select(d => d.ContactId).Distinct().ToListAsync(ct)).ToHashSet();
        var withOpenTask = (await db.Tasks
            .Where(t => t.ContactId != null && contactIds.Contains(t.ContactId) && !t.IsArchived
                && (t.Status == TaskItemStatus.Todo || t.Status == TaskItemStatus.InProgress))
            .Select(t => t.ContactId!).Distinct().ToListAsync(ct)).ToHashSet();
        var owners = await db.Users.Select(u => new { u.Id, u.Name }).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var rows = new List<LostClientDto>();
        foreach (var g in purchases.GroupBy(p => KeyOf(contacts, p.ContactId)))
        {
            var people = g.Select(p => p.ContactId).Distinct().ToList();
            if (people.Any(withOpenDeal.Contains))
            {
                continue;
            }

            var last = g.OrderByDescending(p => p.At).First();
            var daysSince = (int)(now - last.At).TotalDays;
            var dates = g.GroupBy(p => p.Ref).Select(x => x.Min(p => p.At)).OrderBy(d => d).ToList();
            int? interval = dates.Count >= 2 ? (int)Math.Round((dates[^1] - dates[0]).TotalDays / (dates.Count - 1)) : null;

            var status = daysSince >= threshold ? "lost"
                : interval is > 0 && daysSince >= 30 && daysSince > interval.Value * 1.5 ? "sleeping"
                : null;
            if (status is null)
            {
                continue;
            }

            var contact = contacts[last.ContactId];
            rows.Add(new LostClientDto(
                g.Key.Kind, g.Key.Id, NameOf(contacts, g.Key, people), contact.Id, Full(contact), contact.Phone,
                contact.OwnerId, contact.OwnerId is not null ? owners.GetValueOrDefault(contact.OwnerId) : null,
                last.At, daysSince, dates.Count, g.Sum(p => p.Amount), interval, status, people.Any(withOpenTask.Contains)));
        }

        rows = rows.OrderByDescending(r => r.LifetimeRevenue).ThenByDescending(r => r.DaysSince).ToList();
        return new LostClientsDto(threshold, await CurrencyAsync(companyId, ct), rows.Sum(r => r.LifetimeRevenue), rows);
    }

    /// <summary>A call-back task per chosen contact, for the contact's owner (else the person asking), due N days out at 10:00.</summary>
    public async Task<FollowUpTasksResultDto> CreateFollowUpTasksAsync(string companyId, string userId, FollowUpTasksRequest request, CancellationToken ct = default)
    {
        var ids = request.ContactIds.Distinct().ToList();
        var contacts = await db.Contacts.Where(c => c.CompanyId == companyId && ids.Contains(c.Id) && !c.IsArchived)
            .Select(c => new { c.Id, c.OwnerId }).ToListAsync(ct);
        if (contacts.Count == 0)
        {
            throw new NotFoundException("No contacts found");
        }

        var zone = DealNextSteps.CompanyZoneAsync(db, companyId, ct);
        var tz = await zone;
        var now = clock.GetUtcNow().UtcDateTime;
        var today = TimeZoneInfo.ConvertTimeFromUtc(now, tz).Date;
        var due = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(today.AddDays(request.DueInDays).AddHours(10), DateTimeKind.Unspecified), tz);
        if (due <= now)
        {
            due = now.AddHours(1);
        }

        foreach (var c in contacts)
        {
            db.Tasks.Add(new TaskItem
            {
                CompanyId = companyId,
                Title = request.Title.Trim(),
                ContactId = c.Id,
                AssignedTo = c.OwnerId ?? userId,
                DueDate = due,
                Priority = TaskPriority.High,
            });
        }

        await db.SaveChangesAsync(ct);
        return new FollowUpTasksResultDto(contacts.Count, ids.Count - contacts.Count);
    }

    // ---- shared ----

    private async Task<List<Purchase>> PurchasesAsync(string companyId, CancellationToken ct)
    {
        var payments = await db.Payments
            .Where(p => p.CompanyId == companyId && p.Amount > 0 && p.Invoice.Status != InvoiceStatus.Cancelled)
            .Select(p => new Purchase(p.Invoice.ContactId, p.Amount, p.PaidAt, "inv:" + p.InvoiceId))
            .ToListAsync(ct);

        // Won deals that never got an invoice: value on the day they were won (the newest move to a won stage,
        // else the last update for deals without history).
        var wonStageIds = await db.PipelineStages.Where(s => s.Type == PipelineStageType.Won).Select(s => s.Id).ToListAsync(ct);
        var deals = await db.Deals
            .Where(d => d.CompanyId == companyId && !d.IsArchived && d.Value > 0 && d.StageId != null && wonStageIds.Contains(d.StageId)
                && !db.Invoices.Any(i => i.DealId == d.Id))
            .Select(d => new
            {
                d.Id,
                d.ContactId,
                d.Value,
                d.UpdatedAt,
                WonAt = db.DealStageHistory.Where(h => h.DealId == d.Id && wonStageIds.Contains(h.ToStageId)).Max(h => (DateTime?)h.ChangedAt),
            })
            .ToListAsync(ct);

        payments.AddRange(deals.Select(d => new Purchase(d.ContactId, d.Value, d.WonAt ?? d.UpdatedAt, "deal:" + d.Id)));
        return payments;
    }

    private async Task<Dictionary<string, Contact>> ContactsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        return await db.Contacts.Include(c => c.ClientCompany).Where(c => list.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
    }

    private static ClientKey KeyOf(Dictionary<string, Contact> contacts, string contactId) =>
        contacts.TryGetValue(contactId, out var c) && c.ClientCompanyId is not null
            ? new ClientKey("company", c.ClientCompanyId)
            : new ClientKey("contact", contactId);

    private static string NameOf(Dictionary<string, Contact> contacts, ClientKey key, IEnumerable<string> contactIds)
    {
        if (key.Kind == "company")
        {
            return contactIds.Select(id => contacts.GetValueOrDefault(id)?.ClientCompany?.Name).FirstOrDefault(n => n is not null) ?? "—";
        }

        return contacts.TryGetValue(key.Id, out var c) ? Full(c) : "—";
    }

    private static string Full(Contact c) => string.Join(' ', new[] { c.FirstName, c.LastName }.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static AbcReportDto Classify(DateOnly start, DateOnly end, string currency,
        List<(string Kind, string? Id, string Name, decimal Revenue, int Purchases, decimal? Quantity, DateTime? Last)> items)
    {
        var total = items.Sum(i => i.Revenue);
        var ordered = items.OrderByDescending(i => i.Revenue).ThenBy(i => i.Name).ToList();
        var rows = new List<AbcRowDto>(ordered.Count);
        decimal before = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            var share = total > 0 ? item.Revenue / total * 100 : 0;
            // The class depends on where the item starts: whatever begins inside the first 80% is A, even if it crosses it.
            var cls = before < ClassA ? "A" : before < ClassB ? "B" : "C";
            before += share;
            rows.Add(new AbcRowDto(i + 1, item.Kind, item.Id, item.Name, item.Revenue, Round(share), Round(Math.Min(before, 100)), cls,
                item.Purchases, item.Quantity, item.Last));
        }

        var classes = new[] { "A", "B", "C" }.Select(c =>
        {
            var inClass = rows.Where(r => r.Class == c).ToList();
            var revenue = inClass.Sum(r => r.Revenue);
            return new AbcClassDto(c, inClass.Count, revenue, total > 0 ? Round(revenue / total * 100) : 0);
        }).ToList();

        return new AbcReportDto(start, end, currency, total, classes, rows);
    }

    private static decimal Round(decimal v) => Math.Round(v, 1, MidpointRounding.AwayFromZero);

    private async Task<(DateOnly Start, DateOnly End, DateTime FromUtc, DateTime ToUtc, TimeZoneInfo Zone)> PeriodAsync(
        string companyId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await DealNextSteps.CompanyZoneAsync(db, companyId, ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, zone));
        var end = to ?? today;
        var start = from ?? end.AddMonths(-12).AddDays(1);
        if (start > end)
        {
            throw new ValidationAppException(["from must not be after to"]);
        }

        if (end.DayNumber - start.DayNumber > 3 * 366)
        {
            throw new ValidationAppException(["The period can be at most three years"]);
        }

        DateTime Utc(DateOnly d) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), zone);
        return (start, end, Utc(start), Utc(end.AddDays(1)), zone);
    }

    private async Task<string> CurrencyAsync(string companyId, CancellationToken ct) =>
        await db.CompanySettings.Where(c => c.CompanyId == companyId).Select(c => c.Currency).FirstOrDefaultAsync(ct) ?? "TJS";
}
