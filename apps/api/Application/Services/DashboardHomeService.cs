using System.Globalization;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Analytics;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// The home dashboard: KPIs, revenue, forecast, funnel, branches, today's meetings, tasks, finance, activity.
// Pure numbers (no AI calls), so it is cheap to load and works on every plan.
public class DashboardHomeService(IAppDbContext db, IEmailService emailService, IWhatsAppService whatsAppService)
{
    private static readonly DealStage[] FunnelOrder =
        [DealStage.Lead, DealStage.Qualified, DealStage.Proposal, DealStage.Negotiation, DealStage.Won, DealStage.Lost];

    // An unpaid invoice is this likely to be paid inside the forecast window.
    private const decimal InvoiceConfidence = 90m;

    public async Task<DashboardHomeDto> GetAsync(string companyId, string userId, string? branchId, DateTime? nowUtc = null, CancellationToken ct = default)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        branchId = string.IsNullOrWhiteSpace(branchId) ? null : branchId;
        if (branchId is not null && !await db.Branches.AnyAsync(b => b.Id == branchId, ct))
        {
            throw new NotFoundException("Branch not found");
        }

        var timezone = await db.Companies.Where(c => c.Id == companyId).Select(c => c.Timezone).FirstOrDefaultAsync(ct);
        var zone = WorkflowCron.Zone(timezone);
        var currency = await db.CompanySettings.Select(s => s.Currency).FirstOrDefaultAsync(ct) ?? "TJS";

        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var todayStart = ToUtc(local.Date, zone);
        var tomorrowStart = ToUtc(local.Date.AddDays(1), zone);
        var monthStartLocal = new DateTime(local.Year, local.Month, 1);
        var monthStart = ToUtc(monthStartLocal, zone);
        var prevMonthStart = ToUtc(monthStartLocal.AddMonths(-1), zone);
        var yearStartLocal = monthStartLocal.AddMonths(-11);
        var yearStart = ToUtc(yearStartLocal, zone);
        var last30 = now.AddDays(-30);
        var prev30 = now.AddDays(-60);
        var weeksStart = now.AddDays(-56);

        // ---- Raw data (one pass per table) ----
        var deals = await Deals(branchId)
            .Where(d => !d.IsArchived && (d.Stage != DealStage.Won && d.Stage != DealStage.Lost || d.UpdatedAt >= yearStart || d.UpdatedAt >= prev30))
            .Select(d => new DealRow(d.Id, d.Title, d.Value, d.Stage, d.Probability, d.ExpectedCloseDate, d.CreatedAt, d.UpdatedAt,
                d.Contact.CompanyName, d.Contact.FirstName, d.Contact.LastName))
            .ToListAsync(ct);

        var payments = await Payments(branchId)
            .Where(p => p.PaidAt >= (yearStart < prev30 ? yearStart : prev30))
            .Select(p => new PaymentRow(p.Id, p.InvoiceId, p.Invoice.InvoiceNumber, p.Amount, p.PaidAt, p.Invoice.ContactId,
                p.Invoice.Contact.CompanyName, p.Invoice.Contact.FirstName, p.Invoice.Contact.LastName))
            .ToListAsync(ct);

        var openInvoiceRows = await Invoices(branchId)
            .Where(i => i.Status == InvoiceStatus.Sent || i.Status == InvoiceStatus.Overdue)
            .Select(i => new
            {
                i.Id, i.InvoiceNumber, i.Amount, Paid = i.Payments.Select(p => p.Amount).ToList(), i.Status, i.IssueDate, i.DueDate,
                i.LastRemindedAt, i.Contact.CompanyName, i.Contact.FirstName, i.Contact.LastName,
            })
            .ToListAsync(ct);
        var openInvoices = openInvoiceRows
            .Select(i => new InvoiceRow(i.Id, i.InvoiceNumber, i.Amount - i.Paid.Sum(), i.Status, i.IssueDate, i.DueDate,
                i.LastRemindedAt, i.CompanyName, i.FirstName, i.LastName))
            .Where(i => i.Remaining > 0).ToList();
        bool IsOverdue(InvoiceRow i) => i.Status == InvoiceStatus.Overdue || i.DueDate < todayStart;
        var overdueInvoices = openInvoices.Where(IsOverdue).ToList();
        var waitingInvoices = openInvoices.Where(i => !IsOverdue(i)).ToList();

        // ---- KPIs ----
        bool WonIn(DealRow d, DateTime from, DateTime to) => d.Stage == DealStage.Won && d.UpdatedAt >= from && d.UpdatedAt < to;
        var wonThisMonth = deals.Where(d => WonIn(d, monthStart, DateTime.MaxValue)).ToList();
        var wonPrevMonth = deals.Where(d => WonIn(d, prevMonthStart, monthStart)).Sum(d => d.Value);
        var paidThisMonth = payments.Where(p => p.PaidAt >= monthStart).ToList();
        var paidPrevMonth = payments.Where(p => p.PaidAt >= prevMonthStart && p.PaidAt < monthStart).Sum(p => p.Amount);

        var kpis = new List<DashboardKpiDto>
        {
            new("revenue", wonThisMonth.Sum(d => d.Value), Change(wonThisMonth.Sum(d => d.Value), wonPrevMonth), wonThisMonth.Count,
                Weekly(deals.Where(d => d.Stage == DealStage.Won).Select(d => (d.UpdatedAt, d.Value)), weeksStart)),
            new("received", paidThisMonth.Sum(p => p.Amount), Change(paidThisMonth.Sum(p => p.Amount), paidPrevMonth),
                paidThisMonth.Select(p => p.InvoiceId).Distinct().Count(),
                Weekly(payments.Select(p => (p.PaidAt, p.Amount)), weeksStart)),
            new("outstanding", waitingInvoices.Sum(i => i.Remaining),
                Change(waitingInvoices.Where(i => i.IssueDate >= last30).Sum(i => i.Remaining), openInvoices.Where(i => i.IssueDate >= prev30 && i.IssueDate < last30).Sum(i => i.Remaining)),
                waitingInvoices.Count,
                Weekly(openInvoices.Select(i => (i.IssueDate, i.Remaining)), weeksStart)),
            new("overdue", overdueInvoices.Sum(i => i.Remaining),
                Change(overdueInvoices.Where(i => i.DueDate >= last30).Sum(i => i.Remaining), overdueInvoices.Where(i => i.DueDate >= prev30 && i.DueDate < last30).Sum(i => i.Remaining)),
                overdueInvoices.Count,
                Weekly(overdueInvoices.Select(i => (i.DueDate, i.Remaining)), weeksStart)),
        };

        // ---- Revenue by month (12 months, company time zone) ----
        var months = Enumerable.Range(0, 12).Select(k =>
        {
            var fromLocal = yearStartLocal.AddMonths(k);
            var from = ToUtc(fromLocal, zone);
            var to = ToUtc(fromLocal.AddMonths(1), zone);
            return new DashboardMonthDto(
                fromLocal.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                deals.Where(d => WonIn(d, from, to)).Sum(d => d.Value),
                payments.Where(p => p.PaidAt >= from && p.PaidAt < to).Sum(p => p.Amount));
        }).ToList();
        var revenue = new DashboardRevenueDto(months.Sum(m => m.Revenue), kpis[0].ChangePercent, months);

        // ---- Forecast (next 30 days) ----
        var horizon = now.AddDays(30);
        var forecastDeals = deals.Where(d => d.Stage is not (DealStage.Won or DealStage.Lost) && (d.ExpectedCloseDate == null || d.ExpectedCloseDate <= horizon)).ToList();
        var dueSoon = waitingInvoices.Where(i => i.DueDate <= horizon).Sum(i => i.Remaining) + overdueInvoices.Sum(i => i.Remaining) / 2;
        var weighted = forecastDeals.Sum(d => d.Value * d.Probability / 100m);
        var forecastAmount = Math.Round(weighted + dueSoon, 2);
        var confidenceBase = forecastDeals.Sum(d => d.Value) + dueSoon;
        var confidence = confidenceBase == 0 ? 0 : (int)Math.Round((forecastDeals.Sum(d => d.Value * d.Probability) + dueSoon * InvoiceConfidence) / confidenceBase);
        var paidLast30 = payments.Where(p => p.PaidAt >= last30).Sum(p => p.Amount);
        var repeat = payments.Where(p => p.PaidAt >= now.AddDays(-90)).GroupBy(p => p.ContactId)
            .Where(g => g.Count() >= 2)
            .Select(g => (Client: ClientName(g.First().CompanyName, g.First().FirstName, g.First().LastName), Total: g.Sum(p => p.Amount)))
            .OrderByDescending(x => x.Total).ToList();
        var forecast = new DashboardForecastDto(
            forecastAmount,
            Change(forecastAmount, paidLast30),
            Math.Clamp(confidence, 0, 100),
            forecastDeals.Count,
            forecastDeals.Count(d => d.Stage == DealStage.Negotiation),
            repeat.Count,
            repeat.FirstOrDefault().Client);

        // ---- Funnel (open deals now + deals closed in the last 30 days) ----
        bool InFunnel(DealRow d) => d.Stage is not (DealStage.Won or DealStage.Lost) || d.UpdatedAt >= last30;
        var funnelDeals = deals.Where(InFunnel).ToList();
        var stages = FunnelOrder.Select(stage =>
        {
            var inStage = funnelDeals.Where(d => d.Stage == stage).ToList();
            return new DashboardFunnelStageDto(stage.ToString(), inStage.Sum(d => d.Value), inStage.Count,
                inStage.OrderByDescending(d => d.Value).Take(3)
                    .Select(d => new DashboardFunnelDealDto(d.Id, d.Title, ClientName(d.CompanyName, d.FirstName, d.LastName), d.Value)).ToList());
        }).ToList();
        var won30 = funnelDeals.Count(d => d.Stage == DealStage.Won);
        var lost30 = funnelDeals.Count(d => d.Stage == DealStage.Lost);
        var funnel = new DashboardFunnelDto(
            funnelDeals.Where(d => d.Stage is not (DealStage.Won or DealStage.Lost)).Sum(d => d.Value),
            won30 + lost30 == 0 ? 0 : (int)Math.Round(100m * won30 / (won30 + lost30)),
            stages);

        // ---- Branches vs monthly plan (money received this month) ----
        var branches = branchId is null ? await BranchesAsync(monthStart, ct) : [];

        // ---- Today's meetings ----
        var meetings = await Meetings(branchId)
            .Where(m => m.StartAt >= todayStart && m.StartAt < tomorrowStart && m.Status != MeetingStatus.Cancelled)
            .OrderBy(m => m.StartAt)
            .Take(8)
            .Select(m => new DashboardMeetingDto(m.Id, m.Title, m.StartAt, m.EndAt,
                m.Contact == null ? null : (m.Contact.CompanyName ?? (m.Contact.FirstName + " " + (m.Contact.LastName ?? ""))),
                m.Contact == null ? null : (m.Contact.FirstName + " " + (m.Contact.LastName ?? "")),
                m.Organizer.Name, m.Location, m.Description, m.DealId,
                m.Contact != null && m.Contact.Branch != null ? m.Contact.Branch.Name : null,
                m.Status.ToString()))
            .ToListAsync(ct);
        meetings = meetings.Select(m => m with { Client = m.Client?.Trim(), ContactName = m.ContactName?.Trim() }).ToList();

        // ---- Tasks ----
        var tasks = Tasks(branchId).Where(t => !t.IsArchived && t.Status != TaskItemStatus.Archived);
        var openTasks = tasks.Where(t => t.Status != TaskItemStatus.Completed);
        var byStatus = new Dictionary<string, int>
        {
            ["Todo"] = await openTasks.CountAsync(t => t.Status == TaskItemStatus.Todo, ct),
            ["InProgress"] = await openTasks.CountAsync(t => t.Status == TaskItemStatus.InProgress, ct),
            ["Completed"] = await tasks.CountAsync(t => t.Status == TaskItemStatus.Completed && t.UpdatedAt >= last30, ct),
        };
        var byPriorityRaw = await openTasks.GroupBy(t => t.Priority).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var byPriority = Enum.GetValues<TaskPriority>().ToDictionary(p => p.ToString(), p => byPriorityRaw.FirstOrDefault(x => x.Key == p)?.Count ?? 0);
        var overdueTasks = await openTasks.CountAsync(t => t.DueDate != null && t.DueDate < now, ct);
        var myToday = await openTasks
            .Where(t => t.AssignedTo == userId && t.DueDate != null && t.DueDate < tomorrowStart)
            .OrderBy(t => t.DueDate)
            .Take(6)
            .Select(t => new DashboardMyTaskDto(t.Id, t.Title, t.DueDate, t.Priority.ToString(), t.DueDate < now))
            .ToListAsync(ct);
        var tasksDto = new DashboardTasksDto(byStatus.Values.Sum(), byStatus, byPriority, overdueTasks, myToday);

        // ---- Finance (30 days) ----
        var finance = new DashboardFinanceDto(
            paidLast30,
            waitingInvoices.Sum(i => i.Remaining),
            overdueInvoices.Sum(i => i.Remaining),
            overdueInvoices
                .Select(i => new DashboardOverdueInvoiceDto(i.Id, i.Number, ClientName(i.CompanyName, i.FirstName, i.LastName) ?? "—", i.Remaining,
                    Math.Max(1, (int)Math.Ceiling((now - i.DueDate).TotalDays)), i.LastRemindedAt))
                .OrderByDescending(i => i.DaysOverdue).ThenByDescending(i => i.Amount)
                .Take(5).ToList());

        // ---- Activity (30 days) ----
        var activity = await ActivityAsync(branchId, deals, payments, last30, ct);

        // ---- Footer ----
        var footer = new DashboardFooterDto(
            await Contacts(branchId).CountAsync(c => !c.IsArchived, ct),
            await openTasks.CountAsync(ct),
            await db.TimeEntries.Where(te => te.UserId == userId && te.StartedAt >= todayStart && te.DurationSec != null).SumAsync(te => te.DurationSec!.Value, ct));

        var greeting = new DashboardGreetingDto(meetings.Count, overdueInvoices.Count, forecastAmount);

        return new DashboardHomeDto(currency, zone.Id, greeting, kpis, revenue, forecast, funnel, branches, meetings, tasksDto, finance, activity, footer);
    }

    // "Напомнить": a short payment reminder to the client by e-mail (connected mailbox) or WhatsApp, whichever works.
    public async Task<DashboardRemindResultDto> RemindAsync(string companyId, string userId, string invoiceId, CancellationToken ct = default)
    {
        var invoice = await db.Invoices.Include(i => i.Contact).Include(i => i.Payments)
            .SingleOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new NotFoundException("Invoice not found");
        if (invoice.Status is InvoiceStatus.Paid or InvoiceStatus.Cancelled or InvoiceStatus.Draft)
        {
            throw new CodedAppException("invoice_not_open", "Only a sent, unpaid invoice can be reminded about");
        }

        var currency = await db.CompanySettings.Select(s => s.Currency).FirstOrDefaultAsync(ct) ?? invoice.Currency;
        var remaining = invoice.Amount - invoice.Payments.Sum(p => p.Amount);
        var amount = remaining.ToString("#,0.##", CultureInfo.InvariantCulture).Replace(",", " ");
        var subject = $"Напоминание об оплате счёта № {invoice.InvoiceNumber}";
        var body = $"Здравствуйте, {invoice.Contact.FirstName}!\n\nНапоминаем об оплате счёта № {invoice.InvoiceNumber} на сумму {amount} {currency}. " +
                   $"Срок оплаты: {invoice.DueDate:dd.MM.yyyy}.\n\nЕсли счёт уже оплачен, пожалуйста, не обращайте внимания на это сообщение. Спасибо!";

        var hasMailbox = await db.OAuthConnections.AnyAsync(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft), ct);
        var hasWhatsApp = await db.WhatsAppAccounts.AnyAsync(a => a.IsActive, ct);

        string channel;
        if (!string.IsNullOrWhiteSpace(invoice.Contact.Email) && hasMailbox)
        {
            await emailService.SendAsync(companyId, userId, new SendEmailRequest(invoice.ContactId, subject, body), ct);
            channel = "email";
        }
        else if (!string.IsNullOrWhiteSpace(invoice.Contact.Phone) && hasWhatsApp)
        {
            await whatsAppService.SendAsync(companyId, new SendWhatsAppRequest(invoice.ContactId, body), ct);
            channel = "whatsapp";
        }
        else
        {
            throw new CodedAppException("no_reminder_channel",
                "The client has no e-mail or phone we can reach: connect Gmail/Outlook or WhatsApp, or add contact details");
        }

        invoice.LastRemindedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new DashboardRemindResultDto(channel, invoice.LastRemindedAt.Value);
    }

    private async Task<IReadOnlyList<DashboardBranchDto>> BranchesAsync(DateTime monthStart, CancellationToken ct)
    {
        var list = await db.Branches.OrderByDescending(b => b.IsHeadquarters).ThenBy(b => b.Name)
            .Select(b => new { b.Id, b.Name, b.MonthlyRevenueTarget }).ToListAsync(ct);
        if (list.Count == 0)
        {
            return [];
        }

        var received = (await db.Payments.Where(p => p.PaidAt >= monthStart && p.Invoice.Contact.BranchId != null)
                .Select(p => new { BranchId = p.Invoice.Contact.BranchId!, p.Amount })
                .ToListAsync(ct))
            .GroupBy(p => p.BranchId)
            .Select(g => new { BranchId = g.Key, Total = g.Sum(p => p.Amount) })
            .ToList();

        return list.Select(b =>
        {
            var total = received.FirstOrDefault(r => r.BranchId == b.Id)?.Total ?? 0;
            int? percent = b.MonthlyRevenueTarget is > 0 ? (int)Math.Round(100m * total / b.MonthlyRevenueTarget.Value) : null;
            return new DashboardBranchDto(b.Id, b.Name, total, b.MonthlyRevenueTarget, percent);
        }).ToList();
    }

    private async Task<IReadOnlyList<DashboardActivityDto>> ActivityAsync(string? branchId, List<DealRow> deals, List<PaymentRow> payments, DateTime since, CancellationToken ct)
    {
        var items = new List<DashboardActivityDto>();
        items.AddRange(payments.Where(p => p.PaidAt >= since).Select(p =>
            new DashboardActivityDto("payment", "money", p.InvoiceNumber, ClientName(p.CompanyName, p.FirstName, p.LastName), p.Amount, null, p.InvoiceId, p.PaidAt)));
        items.AddRange(deals.Where(d => d.CreatedAt >= since).Select(d =>
            new DashboardActivityDto("deal", "deals", d.Title, ClientName(d.CompanyName, d.FirstName, d.LastName), d.Value, null, d.Id, d.CreatedAt)));

        var contracts = await db.Contracts
            .Where(c => !c.IsArchived && c.SignedAt != null && c.SignedAt >= since && (branchId == null || (c.Contact != null && c.Contact.BranchId == branchId)))
            .OrderByDescending(c => c.SignedAt).Take(10)
            .Select(c => new DashboardActivityDto("contract", "deals", c.Title, c.CounterpartyName, null, null, c.Id, c.SignedAt!.Value))
            .ToListAsync(ct);
        items.AddRange(contracts);

        var done = await Tasks(branchId)
            .Where(t => t.Status == TaskItemStatus.Completed && t.UpdatedAt >= since)
            .OrderByDescending(t => t.UpdatedAt).Take(10)
            .Select(t => new DashboardActivityDto("task", "team", t.Title, t.Assignee != null ? t.Assignee.Name : null, null, null, t.Id, t.UpdatedAt))
            .ToListAsync(ct);
        items.AddRange(done);

        var messages = await db.Communications
            .Where(c => c.Direction == CommunicationDirection.Inbound && c.DeletedAt == null && c.Timestamp >= since
                        && (branchId == null || (c.Contact != null && c.Contact.BranchId == branchId)))
            .OrderByDescending(c => c.Timestamp).Take(10)
            .Select(c => new
            {
                c.Id, c.ConversationId, c.Content, c.Channel, c.Timestamp,
                Name = c.Contact == null ? null : (c.Contact.FirstName + " " + (c.Contact.LastName ?? "")),
            })
            .ToListAsync(ct);
        items.AddRange(messages.Select(m => new DashboardActivityDto("message", "team",
            m.Content.Length > 120 ? m.Content[..120] : m.Content, m.Name?.Trim(), null, m.Channel.ToString(), m.ConversationId ?? m.Id, m.Timestamp)));

        return items.OrderByDescending(i => i.At).Take(20).ToList();
    }

    // ---- Branch-aware queries ----
    private IQueryable<Deal> Deals(string? branchId) => branchId is null ? db.Deals : db.Deals.Where(d => d.Contact.BranchId == branchId);
    private IQueryable<Invoice> Invoices(string? branchId) => branchId is null ? db.Invoices : db.Invoices.Where(i => i.Contact.BranchId == branchId);
    private IQueryable<Payment> Payments(string? branchId) => branchId is null ? db.Payments : db.Payments.Where(p => p.Invoice.Contact.BranchId == branchId);
    private IQueryable<Contact> Contacts(string? branchId) => branchId is null ? db.Contacts : db.Contacts.Where(c => c.BranchId == branchId);
    private IQueryable<Meeting> Meetings(string? branchId) => branchId is null ? db.Meetings : db.Meetings.Where(m => m.Contact != null && m.Contact.BranchId == branchId);
    private IQueryable<TaskItem> Tasks(string? branchId) => branchId is null
        ? db.Tasks
        : db.Tasks.Where(t => (t.Assignee != null && t.Assignee.BranchId == branchId) || (t.Contact != null && t.Contact.BranchId == branchId));

    // ---- Helpers ----
    public static decimal? Change(decimal current, decimal previous) =>
        previous == 0 ? null : Math.Round((current - previous) / previous * 100m, 1);

    // Eight weekly totals ending now, oldest first (the KPI sparkline).
    public static IReadOnlyList<decimal> Weekly(IEnumerable<(DateTime At, decimal Amount)> rows, DateTime from)
    {
        var buckets = new decimal[8];
        foreach (var (at, amount) in rows)
        {
            if (at < from)
            {
                continue;
            }

            var index = (int)((at - from).TotalDays / 7);
            buckets[Math.Min(index, 7)] += amount;
        }

        return buckets;
    }

    public static string? ClientName(string? companyName, string? firstName, string? lastName)
    {
        if (!string.IsNullOrWhiteSpace(companyName))
        {
            return companyName.Trim();
        }

        var name = $"{firstName} {lastName}".Trim();
        return name.Length == 0 ? null : name;
    }

    private static DateTime ToUtc(DateTime local, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);

    private sealed record DealRow(string Id, string Title, decimal Value, DealStage Stage, int Probability, DateTime? ExpectedCloseDate,
        DateTime CreatedAt, DateTime UpdatedAt, string? CompanyName, string FirstName, string? LastName);

    private sealed record PaymentRow(string Id, string InvoiceId, string InvoiceNumber, decimal Amount, DateTime PaidAt, string ContactId,
        string? CompanyName, string FirstName, string? LastName);

    private sealed record InvoiceRow(string Id, string Number, decimal Remaining, InvoiceStatus Status, DateTime IssueDate, DateTime DueDate,
        DateTime? LastRemindedAt, string? CompanyName, string FirstName, string? LastName);
}
