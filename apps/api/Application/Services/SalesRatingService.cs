using BusinessOS.Application.Abstraction;
using BusinessOS.Application.ViewModels.Attendance;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// The managers' leaderboard for a period: what each person actually won (deals that reached a won stage
/// inside the period, by the stage history - or, for a deal with no history at all, its last update - and are
/// still won), lost, opened, their tasks and outgoing
/// messages, plus hours from the attendance log. Ranked by won value, then won count.
/// Money is summed in memory (SQLite in tests cannot sum decimals; the volumes are small).
/// </summary>
public class SalesRatingService(IAppDbContext db, AttendanceService attendance, TimeProvider clock)
{
    public async Task<SalesRatingDto> GetAsync(string companyId, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var (_, tz) = await attendance.ScheduleAsync(companyId, ct);
        var zone = WorkflowCron.Zone(tz);
        var (start, end) = AttendanceService.Range(from, to, attendance.Today(zone));
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(start.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), zone);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(end.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), zone);
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        var users = await db.Users
            .Where(u => u.CompanyId == companyId && u.Status == UserStatus.Active && u.Role != Role.ReadOnly)
            .Select(u => new { u.Id, u.Name, u.AvatarUrl, u.Role })
            .ToListAsync(ct);

        var stageTypes = await db.PipelineStages.Select(s => new { s.Id, s.Type }).ToDictionaryAsync(s => s.Id, s => s.Type, ct);

        // Closings in the period, newest move per deal; the deal must still sit on a stage of that type.
        var moves = await db.DealStageHistory
            .Where(h => h.ChangedAt >= fromUtc && h.ChangedAt < toUtc)
            .Select(h => new { h.DealId, h.ToStageId, h.ChangedAt })
            .ToListAsync(ct);
        var closedIds = moves
            .Where(m => stageTypes.TryGetValue(m.ToStageId, out var t) && t != PipelineStageType.Open)
            .Select(m => m.DealId).Distinct().ToList();

        // Deals closed without any stage history (imported or seeded data): their last update stands in for the move.
        var closedStageIds = stageTypes.Where(kv => kv.Value != PipelineStageType.Open).Select(kv => kv.Key).ToList();
        closedIds.AddRange(await db.Deals
            .Where(d => d.StageId != null && closedStageIds.Contains(d.StageId) && d.UpdatedAt >= fromUtc && d.UpdatedAt < toUtc
                && !db.DealStageHistory.Any(h => h.DealId == d.Id))
            .Select(d => d.Id)
            .ToListAsync(ct));

        var deals = await db.Deals
            .Where(d => d.OwnerId != null && (closedIds.Contains(d.Id) || (d.CreatedAt >= fromUtc && d.CreatedAt < toUtc)))
            .Select(d => new { d.Id, d.OwnerId, d.StageId, d.Value, d.CreatedAt })
            .ToListAsync(ct);

        PipelineStageType? TypeOf(string? stageId) => stageId is not null && stageTypes.TryGetValue(stageId, out var t) ? t : null;
        var closedSet = closedIds.ToHashSet();
        var won = deals.Where(d => closedSet.Contains(d.Id) && TypeOf(d.StageId) == PipelineStageType.Won).ToList();
        var lost = deals.Where(d => closedSet.Contains(d.Id) && TypeOf(d.StageId) == PipelineStageType.Lost).ToList();
        var created = deals.Where(d => d.CreatedAt >= fromUtc && d.CreatedAt < toUtc).ToList();

        // No completion timestamp on tasks: a completed task last touched inside the period counts.
        var tasks = await db.Tasks
            .Where(t => t.AssignedTo != null && (
                (t.Status == TaskItemStatus.Completed && t.UpdatedAt >= fromUtc && t.UpdatedAt < toUtc) ||
                ((t.Status == TaskItemStatus.Todo || t.Status == TaskItemStatus.InProgress) && t.DueDate != null && t.DueDate < nowUtc)))
            .Select(t => new { t.AssignedTo, t.Status })
            .ToListAsync(ct);

        var messages = await db.Communications.IgnoreQueryFilters()
            .Where(c => c.CompanyId == companyId && c.Direction == CommunicationDirection.Outbound && c.SenderUserId != null
                && c.Timestamp >= fromUtc && c.Timestamp < toUtc && c.DeletedAt == null)
            .GroupBy(c => c.SenderUserId!)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, ct);

        var days = await db.WorkDays.Where(w => w.Date >= start && w.Date <= end).ToListAsync(ct);

        var rows = users.Select(u =>
        {
            var w = won.Where(d => d.OwnerId == u.Id).ToList();
            var l = lost.Count(d => d.OwnerId == u.Id);
            var wonValue = w.Sum(d => d.Value);
            var own = days.Where(d => d.UserId == u.Id).ToList();
            return new
            {
                u,
                WonCount = w.Count,
                WonValue = wonValue,
                Lost = l,
                New = created.Count(d => d.OwnerId == u.Id),
                Done = tasks.Count(t => t.AssignedTo == u.Id && t.Status == TaskItemStatus.Completed),
                Overdue = tasks.Count(t => t.AssignedTo == u.Id && t.Status != TaskItemStatus.Completed),
                Messages = messages.GetValueOrDefault(u.Id),
                Worked = own.Sum(attendance.Worked),
                Late = own.Count(d => d.LateMinutes > 0),
            };
        })
        .OrderByDescending(r => r.WonValue).ThenByDescending(r => r.WonCount).ThenByDescending(r => r.Done).ThenBy(r => r.u.Name)
        .Select((r, i) => new SalesRatingRowDto(
            i + 1, r.u.Id, r.u.Name, r.u.AvatarUrl, r.u.Role,
            r.WonCount, r.WonValue, r.Lost, r.New,
            r.WonCount + r.Lost > 0 ? (int)Math.Round(100.0 * r.WonCount / (r.WonCount + r.Lost)) : null,
            r.WonCount > 0 ? LineItems.Money(r.WonValue / r.WonCount) : 0,
            r.Done, r.Overdue, r.Messages, r.Worked, r.Late))
        .ToList();

        var currency = await db.CompanySettings.Where(c => c.CompanyId == companyId).Select(c => c.Currency).FirstOrDefaultAsync(ct) ?? "TJS";
        return new SalesRatingDto(start, end, currency, rows);
    }
}
