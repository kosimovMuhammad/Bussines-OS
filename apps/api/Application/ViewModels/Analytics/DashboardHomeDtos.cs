namespace BusinessOS.Application.ViewModels.Analytics;

// Everything the home dashboard draws, in one response. Money is in the company currency; "today" and months are in
// the company time zone. With a branchId every number is limited to that branch (by the contact's branch).

public record DashboardKpiDto(
    string Key,               // revenue | received | outstanding | overdue
    decimal Value,
    decimal? ChangePercent,   // vs the previous month; null when there is nothing to compare with
    int Count,                // won deals / paid invoices / waiting invoices / overdue invoices
    IReadOnlyList<decimal> Trend); // last 8 weeks, oldest first

public record DashboardMonthDto(string Period, decimal Revenue, decimal Paid);

public record DashboardRevenueDto(decimal Total, decimal? ChangePercent, IReadOnlyList<DashboardMonthDto> Months);

public record DashboardForecastDto(
    decimal Amount,
    decimal? GrowthPercent,   // vs money received in the last 30 days
    int ConfidencePercent,
    int DealsCount,
    int FinalStageDeals,
    int RepeatClients,
    string? TopClient);

public record DashboardFunnelDealDto(string Id, string Title, string? Client, decimal Value);

public record DashboardFunnelStageDto(string Stage, decimal Value, int Count, IReadOnlyList<DashboardFunnelDealDto> TopDeals);

public record DashboardFunnelDto(decimal OpenValue, int ConversionPercent, IReadOnlyList<DashboardFunnelStageDto> Stages);

public record DashboardBranchDto(string Id, string Name, decimal Revenue, decimal? Target, int? Percent);

public record DashboardMeetingDto(
    string Id,
    string Title,
    DateTime StartAt,
    DateTime EndAt,
    string? Client,
    string? ContactName,
    string? OwnerName,
    string? Location,
    string? Description,
    string? DealId,
    string? BranchName,
    string Status);

public record DashboardMyTaskDto(string Id, string Title, DateTime? DueDate, string Priority, bool Overdue);

public record DashboardTasksDto(
    int Total,
    IReadOnlyDictionary<string, int> ByStatus,   // Todo / InProgress / Completed (completed in the last 30 days)
    IReadOnlyDictionary<string, int> ByPriority, // open tasks: Low / Medium / High / Urgent
    int Overdue,
    IReadOnlyList<DashboardMyTaskDto> MyToday);

public record DashboardOverdueInvoiceDto(
    string Id,
    string Number,
    string Client,
    decimal Amount,
    int DaysOverdue,
    DateTime? LastRemindedAt);

public record DashboardFinanceDto(decimal Paid, decimal Outstanding, decimal Overdue, IReadOnlyList<DashboardOverdueInvoiceDto> OverdueInvoices);

public record DashboardActivityDto(
    string Kind,     // payment | deal | task | message | contract
    string Group,    // money | deals | team
    string Title,    // invoice number / deal title / task title / message text / contract title
    string? Subtitle, // client or person
    decimal? Amount,
    string? Channel, // messages only
    string EntityId,
    DateTime At);

public record DashboardFooterDto(int Contacts, int OpenTasks, int TimeTodaySec);

public record DashboardGreetingDto(int MeetingsToday, int OverdueInvoices, decimal Forecast);

public record DashboardHomeDto(
    string Currency,
    string TimeZone,
    DashboardGreetingDto Greeting,
    IReadOnlyList<DashboardKpiDto> Kpis,
    DashboardRevenueDto Revenue,
    DashboardForecastDto Forecast,
    DashboardFunnelDto Funnel,
    IReadOnlyList<DashboardBranchDto> Branches,
    IReadOnlyList<DashboardMeetingDto> Meetings,
    DashboardTasksDto Tasks,
    DashboardFinanceDto Finance,
    IReadOnlyList<DashboardActivityDto> Activity,
    DashboardFooterDto Footer);

public record DashboardRemindResultDto(string Channel, DateTime RemindedAt);
