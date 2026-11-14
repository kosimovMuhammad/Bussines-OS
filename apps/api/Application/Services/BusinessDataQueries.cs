using System.Globalization;
using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// A computed answer for "Ask your data": the numbers come from the database, never from the model. The model only
// picks which report fits the question and writes one sentence about the result.
//   Headline : the one number to show big (e.g. last month's revenue), with its unit
//   Series   : points for the chart (label -> value)
//   Columns / Rows : the same data as a table (also used for CSV export)
public record DataPoint(string Label, decimal Value);

public record DataAnswer(
    string Report,
    string Metric,
    string? Period,
    string? Grouping,
    decimal? Headline,
    string? HeadlineLabel,
    string Unit,
    IReadOnlyList<DataPoint> Series,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows);

// Revenue = money actually received (payments by their paid date), so it matches what the company sees in the bank.
// Every query takes an explicit companyId and ignores the per-request filters: it also runs in background jobs.
public class BusinessDataQueries(IAppDbContext db)
{
    public static readonly string[] Reports =
    [
        "revenue_by_month", "revenue_by_branch", "top_clients", "average_check", "unpaid_invoices", "deals_by_stage", "top_salesperson", "stale_contacts",
    ];

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public Task<DataAnswer> RunAsync(string companyId, string report, int months, int days, int limit, string? branch, CancellationToken ct) => report switch
    {
        "revenue_by_branch" => RevenueByBranchAsync(companyId, Math.Clamp(months, 1, 12), ct),
        "top_clients" => TopClientsAsync(companyId, Math.Clamp(limit, 3, 20), Math.Clamp(months, 1, 24), ct),
        "average_check" => AverageCheckAsync(companyId, Math.Clamp(months, 1, 12), branch, ct),
        "unpaid_invoices" => UnpaidInvoicesAsync(companyId, Math.Clamp(days, 0, 365), ct),
        "deals_by_stage" => DealsByStageAsync(companyId, ct),
        "top_salesperson" => TopSalespeopleAsync(companyId, Math.Clamp(months, 1, 24), ct),
        "stale_contacts" => StaleContactsAsync(companyId, Math.Clamp(days, 1, 365), ct),
        _ => RevenueByMonthAsync(companyId, Math.Clamp(months, 1, 24), ct),
    };

    public async Task<DataAnswer> RevenueByMonthAsync(string companyId, int months, CancellationToken ct)
    {
        var start = MonthStart(DateTime.UtcNow).AddMonths(-(months - 1));
        var paid = await Payments(companyId, start).Select(p => new { p.PaidAt, p.Amount }).ToListAsync(ct);
        var series = Enumerable.Range(0, months).Select(i => start.AddMonths(i))
            .Select(m => new DataPoint(MonthLabel(m), paid.Where(p => p.PaidAt >= m && p.PaidAt < m.AddMonths(1)).Sum(p => p.Amount)))
            .ToList();
        return new DataAnswer("revenue_by_month", "revenue", $"{months}m", "month", series[^1].Value, series[^1].Label, "TJS", series,
            ["Месяц", "Выручка, TJS"], series.Select(s => Row(s.Label, Money(s.Value))).ToList());
    }

    public async Task<DataAnswer> RevenueByBranchAsync(string companyId, int months, CancellationToken ct)
    {
        var start = MonthStart(DateTime.UtcNow).AddMonths(-(months - 1));
        var rows = await Payments(companyId, start)
            .Select(p => new { Branch = p.Invoice.Contact.Branch != null ? p.Invoice.Contact.Branch.Name : null, p.Amount })
            .ToListAsync(ct);
        var series = rows.GroupBy(r => r.Branch ?? "Без филиала").Select(g => new DataPoint(g.Key, g.Sum(r => r.Amount)))
            .OrderByDescending(p => p.Value).ToList();
        return new DataAnswer("revenue_by_branch", "revenue", $"{months}m", "branch", series.Sum(s => s.Value), "Всего", "TJS", series,
            ["Филиал", "Выручка, TJS"], series.Select(s => Row(s.Label, Money(s.Value))).ToList());
    }

    public async Task<DataAnswer> TopClientsAsync(string companyId, int limit, int months, CancellationToken ct)
    {
        var start = MonthStart(DateTime.UtcNow).AddMonths(-(months - 1));
        var rows = await Payments(companyId, start)
            .Select(p => new { Name = p.Invoice.Contact.FirstName + " " + p.Invoice.Contact.LastName, Company = p.Invoice.Contact.CompanyName, p.Amount })
            .ToListAsync(ct);
        var series = rows.GroupBy(r => (r.Name.Trim(), r.Company))
            .Select(g => (Point: new DataPoint(g.Key.Item1, g.Sum(r => r.Amount)), g.Key.Company))
            .OrderByDescending(x => x.Point.Value).Take(limit).ToList();
        return new DataAnswer("top_clients", "revenue", $"{months}m", "client", series.FirstOrDefault().Point?.Value, series.FirstOrDefault().Point?.Label, "TJS",
            series.Select(s => s.Point).ToList(), ["Клиент", "Компания", "Оплачено, TJS"],
            series.Select(s => Row(s.Point.Label, s.Company ?? "", Money(s.Point.Value))).ToList());
    }

    public async Task<DataAnswer> AverageCheckAsync(string companyId, int months, string? branch, CancellationToken ct)
    {
        var start = MonthStart(DateTime.UtcNow).AddMonths(-(months - 1));
        var invoices = db.Invoices.IgnoreQueryFilters().Where(i => i.CompanyId == companyId && i.Status == Domain.Enums.InvoiceStatus.Paid && i.IssueDate >= start);
        if (!string.IsNullOrWhiteSpace(branch))
        {
            var b = branch.Trim().ToLower();
            invoices = invoices.Where(i => i.Contact.Branch != null && (i.Contact.Branch.Name.ToLower().Contains(b) || (i.Contact.Branch.City != null && i.Contact.Branch.City.ToLower().Contains(b))));
        }

        var rows = await invoices.Select(i => new { i.IssueDate, i.Amount }).ToListAsync(ct);
        var series = Enumerable.Range(0, months).Select(i => start.AddMonths(i))
            .Select(m =>
            {
                var inMonth = rows.Where(r => r.IssueDate >= m && r.IssueDate < m.AddMonths(1)).ToList();
                return new DataPoint(MonthLabel(m), inMonth.Count == 0 ? 0 : Math.Round(inMonth.Average(r => r.Amount)));
            }).ToList();
        var overall = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => r.Amount));
        return new DataAnswer("average_check", "average_check", $"{months}m", "month", overall, branch is null ? "Средний чек" : $"Средний чек · {branch}", "TJS", series,
            ["Месяц", "Средний чек, TJS"], series.Select(s => Row(s.Label, Money(s.Value))).ToList());
    }

    public async Task<DataAnswer> UnpaidInvoicesAsync(string companyId, int minDaysOverdue, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var open = await db.Invoices.IgnoreQueryFilters()
            .Where(i => i.CompanyId == companyId && (i.Status == Domain.Enums.InvoiceStatus.Sent || i.Status == Domain.Enums.InvoiceStatus.Overdue))
            .Select(i => new
            {
                i.InvoiceNumber, i.Amount, i.DueDate, Name = i.Contact.FirstName + " " + i.Contact.LastName,
                Paid = db.Payments.IgnoreQueryFilters().Where(p => p.InvoiceId == i.Id).Sum(p => (decimal?)p.Amount) ?? 0,
            })
            .ToListAsync(ct);
        var due = open.Select(i => (i.InvoiceNumber, Name: i.Name.Trim(), Left: i.Amount - i.Paid, Days: (int)Math.Floor((now - i.DueDate).TotalDays)))
            .Where(i => i.Left > 0 && i.Days >= minDaysOverdue).OrderByDescending(i => i.Days).ToList();
        return new DataAnswer("unpaid_invoices", "receivables", minDaysOverdue > 0 ? $">{minDaysOverdue}d" : null, "client", due.Sum(d => d.Left), "К оплате", "TJS",
            due.GroupBy(d => d.Name).Select(g => new DataPoint(g.Key, g.Sum(d => d.Left))).OrderByDescending(p => p.Value).ToList(),
            ["Счёт", "Клиент", "Остаток, TJS", "Просрочка, дней"],
            due.Select(d => Row(d.InvoiceNumber, d.Name, Money(d.Left), Math.Max(d.Days, 0).ToString(Ru))).ToList());
    }

    public async Task<DataAnswer> DealsByStageAsync(string companyId, CancellationToken ct)
    {
        var deals = await db.Deals.IgnoreQueryFilters().Where(d => d.CompanyId == companyId && !d.IsArchived)
            .Select(d => new { Stage = d.PipelineStage != null ? d.PipelineStage.Name : d.Stage.ToString(), Order = d.PipelineStage != null ? d.PipelineStage.Order : (int)d.Stage, d.Value, Legacy = d.Stage })
            .ToListAsync(ct);
        var groups = deals.GroupBy(d => (d.Stage, d.Order)).OrderBy(g => g.Key.Order).ToList();
        var open = deals.Where(d => d.Legacy is not (Domain.Enums.DealStage.Won or Domain.Enums.DealStage.Lost)).Sum(d => d.Value);
        return new DataAnswer("deals_by_stage", "deals", null, "stage", open, "В работе", "TJS",
            groups.Select(g => new DataPoint(g.Key.Stage, g.Sum(d => d.Value))).ToList(),
            ["Этап", "Сделок", "Сумма, TJS"], groups.Select(g => Row(g.Key.Stage, g.Count().ToString(Ru), Money(g.Sum(d => d.Value)))).ToList());
    }

    public async Task<DataAnswer> TopSalespeopleAsync(string companyId, int months, CancellationToken ct)
    {
        var start = MonthStart(DateTime.UtcNow).AddMonths(-(months - 1));
        var won = await db.Deals.IgnoreQueryFilters()
            .Where(d => d.CompanyId == companyId && d.Stage == Domain.Enums.DealStage.Won && d.UpdatedAt >= start)
            .Select(d => new { Name = d.Owner != null ? d.Owner.Name : "—", d.Value })
            .ToListAsync(ct);
        var groups = won.GroupBy(d => d.Name).Select(g => (Name: g.Key, Count: g.Count(), Sum: g.Sum(d => d.Value))).OrderByDescending(g => g.Sum).ToList();
        return new DataAnswer("top_salesperson", "won_deals", $"{months}m", "employee", groups.FirstOrDefault().Sum, groups.FirstOrDefault().Name, "TJS",
            groups.Select(g => new DataPoint(g.Name, g.Sum)).ToList(), ["Сотрудник", "Выиграно сделок", "Сумма, TJS"],
            groups.Select(g => Row(g.Name, g.Count.ToString(Ru), Money(g.Sum))).ToList());
    }

    public async Task<DataAnswer> StaleContactsAsync(string companyId, int days, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-days);
        var contacts = await db.Contacts.IgnoreQueryFilters()
            .Where(c => c.CompanyId == companyId && !c.IsArchived
                        && !db.Communications.IgnoreQueryFilters().Any(m => m.ContactId == c.Id && m.Timestamp >= since))
            .Select(c => new
            {
                Name = c.FirstName + " " + c.LastName, c.Phone,
                Last = db.Communications.IgnoreQueryFilters().Where(m => m.ContactId == c.Id).Max(m => (DateTime?)m.Timestamp),
            })
            .OrderBy(c => c.Last).Take(50).ToListAsync(ct);
        return new DataAnswer("stale_contacts", "contacts", $"{days}d", null, contacts.Count, "Клиентов без связи", "",
            [], ["Клиент", "Телефон", "Последний контакт"],
            contacts.Select(c => Row(c.Name.Trim(), c.Phone ?? "", c.Last?.ToString("dd.MM.yyyy", Ru) ?? "никогда")).ToList());
    }

    // Compact facts for the assistant: enough to answer typical owner questions without letting the model guess.
    public async Task<object> SnapshotAsync(string companyId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var tomorrow = now.Date.AddDays(1);
        var revenue = await RevenueByMonthAsync(companyId, 6, ct);
        var thisMonth = await RevenueByBranchAsync(companyId, 1, ct);
        var lastMonthStart = MonthStart(now).AddMonths(-1);
        var lastMonthByBranch = (await Payments(companyId, lastMonthStart).Where(p => p.PaidAt < MonthStart(now))
                .Select(p => new { Branch = p.Invoice.Contact.Branch != null ? p.Invoice.Contact.Branch.Name : null, p.Amount }).ToListAsync(ct))
            .GroupBy(r => r.Branch ?? "Без филиала").Select(g => new { branch = g.Key, revenue = g.Sum(r => r.Amount) }).ToList();
        var stages = await DealsByStageAsync(companyId, ct);
        var unpaid = await UnpaidInvoicesAsync(companyId, 0, ct);
        var openDeals = await db.Deals.IgnoreQueryFilters()
            .Where(d => d.CompanyId == companyId && !d.IsArchived && d.Stage != Domain.Enums.DealStage.Won && d.Stage != Domain.Enums.DealStage.Lost)
            .OrderByDescending(d => d.Value).Take(15)
            .Select(d => new
            {
                d.Title, stage = d.PipelineStage != null ? d.PipelineStage.Name : d.Stage.ToString(), d.Value, d.Probability,
                d.ExpectedCloseDate, daysInWork = (int)(now - d.CreatedAt).TotalDays,
                client = d.Contact.FirstName + " " + d.Contact.LastName, owner = d.Owner != null ? d.Owner.Name : null,
            })
            .ToListAsync(ct);
        var tasks = await db.Tasks.IgnoreQueryFilters()
            .Where(t => t.CompanyId == companyId && !t.IsArchived && t.Status != Domain.Enums.TaskItemStatus.Completed && t.DueDate != null && t.DueDate < tomorrow.AddDays(1))
            .OrderBy(t => t.DueDate).Take(25)
            .Select(t => new
            {
                t.Title, t.DueDate, priority = t.Priority.ToString(),
                client = t.Contact != null ? t.Contact.FirstName + " " + t.Contact.LastName : null, phone = t.Contact != null ? t.Contact.Phone : null,
                assignee = db.Users.IgnoreQueryFilters().Where(u => u.Id == t.AssignedTo).Select(u => u.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);

        return new
        {
            today = now.ToString("yyyy-MM-dd"),
            currency = "TJS",
            revenueByMonth = revenue.Series.Select(s => new { month = s.Label, revenue = s.Value }),
            revenueThisMonthByBranch = thisMonth.Series.Select(s => new { branch = s.Label, revenue = s.Value }),
            revenueLastMonthByBranch = lastMonthByBranch,
            pipeline = stages.Rows,
            openDealsLargest = openDeals,
            unpaidInvoices = unpaid.Rows.Take(25),
            unpaidTotal = unpaid.Headline,
            tasksDueTodayOrTomorrowOrOverdue = tasks,
        };
    }

    private IQueryable<Payment> Payments(string companyId, DateTime from) =>
        db.Payments.IgnoreQueryFilters().Where(p => p.CompanyId == companyId && p.PaidAt >= from);

    private static DateTime MonthStart(DateTime d) => new(d.Year, d.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string MonthLabel(DateTime month) => Ru.TextInfo.ToTitleCase(month.ToString("MMM yyyy", Ru).Replace(".", ""));

    private static string Money(decimal value) => value.ToString("#,0", Ru);

    private static IReadOnlyList<string> Row(params string[] cells) => cells;
}
