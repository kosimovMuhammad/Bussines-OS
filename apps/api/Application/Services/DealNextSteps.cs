using BusinessOS.Application.Abstraction;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// "Next step" of a deal: its earliest open task (soonest due date first; undated tasks after dated ones).
/// An open deal must always have one, so the board can flag deals nobody is working on (state "none") and
/// deals whose step is late ("overdue"). "Today" is the company's local day, not the server's.
/// </summary>
public static class DealNextSteps
{
    public const string None = "none";
    public const string Overdue = "overdue";
    public const string Today = "today";
    public const string Planned = "planned";
    public const string Closed = "closed";

    public static bool IsOpenTask(TaskItem t) =>
        !t.IsArchived && (t.Status == TaskItemStatus.Todo || t.Status == TaskItemStatus.InProgress);

    public static bool IsOpenDeal(Deal d) =>
        d.PipelineStage is not null
            ? d.PipelineStage.Type == PipelineStageType.Open
            : d.Stage is not (DealStage.Won or DealStage.Lost);

    public static NextStepDto? Pick(IEnumerable<TaskItem> tasks) =>
        tasks.Where(IsOpenTask)
            .OrderBy(t => t.DueDate is null)
            .ThenBy(t => t.DueDate)
            .ThenBy(t => t.CreatedAt)
            .Select(t => new NextStepDto(t.Id, t.Title, t.DueDate))
            .FirstOrDefault();

    public static string State(Deal deal, NextStepDto? step, DateTime nowUtc, TimeZoneInfo zone)
    {
        if (!IsOpenDeal(deal)) return Closed;
        if (step is null) return None;
        if (step.DueDate is not { } due) return Planned;

        var dueUtc = DateTime.SpecifyKind(due, DateTimeKind.Utc);
        if (dueUtc < nowUtc) return Overdue;
        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        return TimeZoneInfo.ConvertTimeFromUtc(dueUtc, zone).Date == today ? Today : Planned;
    }

    /// <summary>Open tasks of the given deals, grouped by deal: one query for a whole board.</summary>
    public static async Task<Dictionary<string, NextStepDto>> ForDealsAsync(IAppDbContext db, IReadOnlyCollection<string> dealIds, CancellationToken ct)
    {
        if (dealIds.Count == 0) return [];
        var tasks = await db.Tasks
            .Where(t => t.DealId != null && dealIds.Contains(t.DealId) && !t.IsArchived &&
                        (t.Status == TaskItemStatus.Todo || t.Status == TaskItemStatus.InProgress))
            .ToListAsync(ct);
        return tasks.GroupBy(t => t.DealId!)
            .Select(g => (g.Key, Step: Pick(g)))
            .Where(x => x.Step is not null)
            .ToDictionary(x => x.Key, x => x.Step!);
    }

    public static async Task<TimeZoneInfo> CompanyZoneAsync(IAppDbContext db, string companyId, CancellationToken ct)
    {
        var tz = await db.Companies.Where(c => c.Id == companyId).Select(c => c.Timezone).FirstOrDefaultAsync(ct);
        return WorkflowCron.Zone(tz);
    }
}
