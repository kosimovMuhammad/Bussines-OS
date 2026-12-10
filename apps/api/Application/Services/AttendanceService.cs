using System.Globalization;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Attendance;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Work-day check-in / check-out ("start the working day"), breaks, lateness against the company schedule,
/// and the team attendance report. All calendar days are local to the company time zone.
/// </summary>
public class AttendanceService(IAppDbContext db, TimeProvider clock, IUniqueViolationDetector? uniqueViolations = null)
{
    private static readonly Role[] TeamViewers = [Role.Owner, Role.Admin, Role.Manager];

    // ---- schedule ----

    public async Task<WorkScheduleDto> GetScheduleAsync(string companyId, CancellationToken ct = default)
    {
        var (s, tz) = await ScheduleAsync(companyId, ct);
        return ToDto(s, tz);
    }

    public async Task<WorkScheduleDto> UpdateScheduleAsync(string companyId, Role? role, UpdateWorkScheduleRequest request, CancellationToken ct = default)
    {
        if (role is not (Role.Owner or Role.Admin))
        {
            throw new ForbiddenException("Only Owner/Admin can change the work schedule");
        }

        var settings = await db.CompanySettings.FirstOrDefaultAsync(c => c.CompanyId == companyId, ct);
        if (settings is null)
        {
            settings = new CompanySettings { CompanyId = companyId };
            db.CompanySettings.Add(settings);
        }

        settings.WorkStart = TimeOnly.ParseExact(request.WorkStart, "HH:mm", CultureInfo.InvariantCulture);
        settings.WorkEnd = TimeOnly.ParseExact(request.WorkEnd, "HH:mm", CultureInfo.InvariantCulture);
        settings.WorkDaysMask = request.WorkDays.Distinct().Aggregate(0, (mask, d) => mask | (1 << (d - 1)));
        settings.LateGraceMinutes = request.LateGraceMinutes;
        settings.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);

        return await GetScheduleAsync(companyId, ct);
    }

    // ---- my day ----

    public async Task<MyWorkDayDto> GetMineAsync(string companyId, string userId, CancellationToken ct = default)
    {
        var (schedule, tz) = await ScheduleAsync(companyId, ct);
        var zone = WorkflowCron.Zone(tz);
        var today = Today(zone);
        var day = await db.WorkDays.Include(w => w.User).FirstOrDefaultAsync(w => w.UserId == userId && w.Date == today, ct);
        return new MyWorkDayDto(day is null ? null : ToDto(day), ToDto(schedule, tz), IsWorkday(schedule, today));
    }

    public async Task<MyWorkDayDto> StartAsync(string companyId, string userId, StartWorkDayRequest request, CancellationToken ct = default)
    {
        var (schedule, tz) = await ScheduleAsync(companyId, ct);
        var zone = WorkflowCron.Zone(tz);
        var now = Now();
        var today = Today(zone);

        // Yesterday's day still open: the person forgot to finish it; close it at the scheduled end.
        var forgotten = await db.WorkDays.Where(w => w.UserId == userId && w.Date < today && w.EndedAt == null).ToListAsync(ct);
        foreach (var old in forgotten)
        {
            var scheduledEnd = TimeZoneInfo.ConvertTimeToUtc(Local(old.Date, schedule.WorkEnd), zone);
            var end = scheduledEnd > old.StartedAt ? scheduledEnd : old.StartedAt;
            ClosePause(old, end);
            old.EndedAt = end;
            old.AutoClosed = true;
            old.UpdatedAt = now;
        }

        var day = await db.WorkDays.FirstOrDefaultAsync(w => w.UserId == userId && w.Date == today, ct);
        if (day is not null)
        {
            if (day.EndedAt is null)
            {
                throw new CodedAppException("workday_already_started", "The working day has already started", 409);
            }

            // Finished, then came back the same day: the gap counts as a break.
            day.BreakMinutes += Minutes(day.EndedAt.Value, now);
            day.EndedAt = null;
            day.UpdatedAt = now;
        }
        else
        {
            var user = await db.Users.Where(u => u.Id == userId).Select(u => new { u.BranchId }).FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException("User not found");
            day = new WorkDay
            {
                CompanyId = companyId,
                UserId = userId,
                BranchId = user.BranchId,
                Date = today,
                StartedAt = now,
                LateMinutes = LateMinutes(schedule, today, TimeZoneInfo.ConvertTimeFromUtc(now, zone)),
                StartLatitude = request.Latitude,
                StartLongitude = request.Longitude,
                StartAccuracy = request.Accuracy,
            };
            db.WorkDays.Add(day);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (uniqueViolations?.IsUniqueViolation(ex) == true)
        {
            // A double tap sent two "start" requests at once; the other one already opened today.
            throw new CodedAppException("workday_already_started", "The working day has already started", 409);
        }
        return await GetMineAsync(companyId, userId, ct);
    }

    public async Task<MyWorkDayDto> PauseAsync(string companyId, string userId, CancellationToken ct = default)
    {
        var day = await OpenDayAsync(companyId, userId, ct);
        if (day.PausedAt is not null)
        {
            throw new CodedAppException("workday_already_paused", "The working day is already on a break", 409);
        }

        day.PausedAt = Now();
        day.UpdatedAt = day.PausedAt.Value;
        await db.SaveChangesAsync(ct);
        return await GetMineAsync(companyId, userId, ct);
    }

    public async Task<MyWorkDayDto> ResumeAsync(string companyId, string userId, CancellationToken ct = default)
    {
        var day = await OpenDayAsync(companyId, userId, ct);
        if (day.PausedAt is null)
        {
            throw new CodedAppException("workday_not_paused", "The working day is not on a break", 409);
        }

        var now = Now();
        ClosePause(day, now);
        day.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return await GetMineAsync(companyId, userId, ct);
    }

    public async Task<MyWorkDayDto> EndAsync(string companyId, string userId, EndWorkDayRequest request, CancellationToken ct = default)
    {
        var day = await OpenDayAsync(companyId, userId, ct);
        var now = Now();
        ClosePause(day, now);
        day.EndedAt = now;
        day.Report = string.IsNullOrWhiteSpace(request.Report) ? day.Report : request.Report.Trim();
        day.EndLatitude = request.Latitude;
        day.EndLongitude = request.Longitude;
        day.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return await GetMineAsync(companyId, userId, ct);
    }

    // ---- team report ----

    public async Task<AttendanceReportDto> ReportAsync(string companyId, string requesterId, Role? role, DateOnly? from, DateOnly? to,
        string? userId, string? branchId, CancellationToken ct = default)
    {
        var (schedule, tz) = await ScheduleAsync(companyId, ct);
        var zone = WorkflowCron.Zone(tz);
        var today = Today(zone);
        var (start, end) = Range(from, to, today);

        var seesTeam = role is { } r && TeamViewers.Contains(r);
        if (!seesTeam)
        {
            if (userId is not null && userId != requesterId)
            {
                throw new ForbiddenException("Only Owner/Admin/Manager can see other people's attendance");
            }

            userId = requesterId;
        }

        var usersQuery = db.Users.Where(u => u.CompanyId == companyId && u.Status == UserStatus.Active);
        if (userId is not null)
        {
            usersQuery = usersQuery.Where(u => u.Id == userId);
        }

        if (branchId is not null)
        {
            usersQuery = usersQuery.Where(u => u.BranchId == branchId);
        }

        var users = await usersQuery.OrderBy(u => u.Name).Select(u => new { u.Id, u.Name, u.AvatarUrl, u.CreatedAt }).ToListAsync(ct);
        var ids = users.Select(u => u.Id).ToList();

        var days = await db.WorkDays.Include(w => w.User)
            .Where(w => ids.Contains(w.UserId) && w.Date >= start && w.Date <= end)
            .OrderByDescending(w => w.Date).ThenBy(w => w.StartedAt)
            .ToListAsync(ct);

        // Absences only count from the day the company started using attendance (its first recorded day) and,
        // for each person, from the day they joined: switching the feature on mid-month must not mark everyone
        // absent for the weeks before.
        var trackingStart = await db.WorkDays.Where(w => w.CompanyId == companyId).MinAsync(w => (DateOnly?)w.Date, ct);
        int ExpectedFrom(DateOnly first) => trackingStart is null
            ? 0
            : Enumerable.Range(0, Math.Max(0, end.DayNumber - first.DayNumber + 1))
                .Select(first.AddDays)
                .Count(d => d >= trackingStart && d <= today && IsWorkday(schedule, d));

        var byUser = days.GroupBy(d => d.UserId).ToDictionary(g => g.Key, g => g.ToList());
        var people = users.Select(u =>
        {
            var own = byUser.GetValueOrDefault(u.Id, []);
            var joined = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(u.CreatedAt, zone));
            var expectedDays = ExpectedFrom(joined > start ? joined : start);
            var scheduledWorked = own.Count(d => d.Date <= today && IsWorkday(schedule, d.Date));
            var starts = own.Select(d => TimeZoneInfo.ConvertTimeFromUtc(d.StartedAt, zone).TimeOfDay.TotalMinutes).ToList();
            return new AttendanceSummaryDto(
                u.Id, u.Name, u.AvatarUrl,
                own.Count,
                expectedDays,
                Math.Max(0, expectedDays - scheduledWorked),
                own.Sum(Worked),
                own.Count(d => d.LateMinutes > 0),
                own.Sum(d => d.LateMinutes),
                starts.Count > 0 ? TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(Math.Round(starts.Average()))).ToString("HH:mm", CultureInfo.InvariantCulture) : null,
                own.Count(d => d.AutoClosed),
                own.Any(d => d.Date == today && d.EndedAt is null));
        }).ToList();

        return new AttendanceReportDto(start, end, people, days.Select(ToDto).ToList());
    }

    // ---- helpers shared with the sales rating ----

    internal int Worked(WorkDay d)
    {
        var end = d.EndedAt ?? Now();
        var paused = d.EndedAt is null && d.PausedAt is not null ? Minutes(d.PausedAt.Value, end) : 0;
        return Math.Max(0, Minutes(d.StartedAt, end) - d.BreakMinutes - paused);
    }

    internal static (DateOnly Start, DateOnly End) Range(DateOnly? from, DateOnly? to, DateOnly today)
    {
        var end = to ?? today;
        var start = from ?? new DateOnly(end.Year, end.Month, 1);
        if (start > end)
        {
            throw new ValidationAppException(["from must not be after to"]);
        }

        if (end.DayNumber - start.DayNumber > 366)
        {
            throw new ValidationAppException(["The period can be at most a year"]);
        }

        return (start, end);
    }

    internal async Task<(CompanySettings Settings, string? Timezone)> ScheduleAsync(string companyId, CancellationToken ct)
    {
        var settings = await db.CompanySettings.AsNoTracking().FirstOrDefaultAsync(c => c.CompanyId == companyId, ct)
            ?? new CompanySettings { CompanyId = companyId };
        var tz = await db.Companies.Where(c => c.Id == companyId).Select(c => c.Timezone).FirstOrDefaultAsync(ct);
        return (settings, tz);
    }

    internal DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now(), zone));

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private async Task<WorkDay> OpenDayAsync(string companyId, string userId, CancellationToken ct)
    {
        var (_, tz) = await ScheduleAsync(companyId, ct);
        var today = Today(WorkflowCron.Zone(tz));
        return await db.WorkDays.FirstOrDefaultAsync(w => w.UserId == userId && w.Date == today && w.EndedAt == null, ct)
            ?? throw new CodedAppException("workday_not_started", "The working day has not started", 409);
    }

    private static void ClosePause(WorkDay day, DateTime at)
    {
        if (day.PausedAt is { } paused)
        {
            day.BreakMinutes += Minutes(paused, at);
            day.PausedAt = null;
        }
    }

    private static int Minutes(DateTime from, DateTime to) => Math.Max(0, (int)(to - from).TotalMinutes);

    internal static bool IsWorkday(CompanySettings s, DateOnly date)
    {
        var iso = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
        return (s.WorkDaysMask & (1 << (iso - 1))) != 0;
    }

    // Late only on a scheduled day, and only once past the grace period; then counted from the scheduled start.
    private static int LateMinutes(CompanySettings s, DateOnly date, DateTime nowLocal)
    {
        if (!IsWorkday(s, date))
        {
            return 0;
        }

        var startAt = Local(date, s.WorkStart);
        return nowLocal > startAt.AddMinutes(s.LateGraceMinutes) ? (int)(nowLocal - startAt).TotalMinutes : 0;
    }

    private static DateTime Local(DateOnly date, TimeOnly time) =>
        DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);

    private static WorkScheduleDto ToDto(CompanySettings s, string? tz) => new(
        s.WorkStart.ToString("HH:mm", CultureInfo.InvariantCulture),
        s.WorkEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
        Enumerable.Range(1, 7).Where(d => (s.WorkDaysMask & (1 << (d - 1))) != 0).ToList(),
        s.LateGraceMinutes,
        tz ?? "Asia/Dushanbe");

    private WorkDayDto ToDto(WorkDay d) => new(
        d.Id, d.UserId, d.User?.Name ?? string.Empty, d.BranchId, d.Date, d.StartedAt, d.EndedAt, d.PausedAt, d.BreakMinutes,
        Worked(d), d.LateMinutes, d.AutoClosed,
        d.EndedAt is not null ? "finished" : d.PausedAt is not null ? "paused" : "working",
        d.StartLatitude, d.StartLongitude, d.StartAccuracy, d.Report);
}
