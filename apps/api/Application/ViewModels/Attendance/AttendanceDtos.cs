using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Attendance;

/// <summary>Company work schedule. Times are "HH:mm" in the company zone; WorkDays are ISO weekdays (1 = Monday ... 7 = Sunday).</summary>
public record WorkScheduleDto(string WorkStart, string WorkEnd, IReadOnlyList<int> WorkDays, int LateGraceMinutes, string Timezone);

public record UpdateWorkScheduleRequest(string WorkStart, string WorkEnd, IReadOnlyList<int> WorkDays, int LateGraceMinutes);

/// <summary>Status: working, paused or finished. WorkedMinutes excludes breaks and counts up to now while the day is open.</summary>
public record WorkDayDto(
    string Id,
    string UserId,
    string UserName,
    string? BranchId,
    DateOnly Date,
    DateTime StartedAt,
    DateTime? EndedAt,
    DateTime? PausedAt,
    int BreakMinutes,
    int WorkedMinutes,
    int LateMinutes,
    bool AutoClosed,
    string Status,
    double? StartLatitude,
    double? StartLongitude,
    double? StartAccuracy,
    string? Report);

public record MyWorkDayDto(WorkDayDto? Today, WorkScheduleDto Schedule, bool IsWorkday);

public record StartWorkDayRequest(double? Latitude, double? Longitude, double? Accuracy);

public record EndWorkDayRequest(string? Report, double? Latitude, double? Longitude);

/// <summary>
/// One person over the period. ExpectedDays counts scheduled working days up to today, from the day the company
/// began tracking attendance and the person joined; MissedDays are those with no work day at all.
/// </summary>
public record AttendanceSummaryDto(
    string UserId,
    string UserName,
    string? AvatarUrl,
    int DaysWorked,
    int ExpectedDays,
    int MissedDays,
    int WorkedMinutes,
    int LateDays,
    int LateMinutes,
    string? AverageStart,
    int AutoClosedDays,
    bool WorkingNow);

public record AttendanceReportDto(DateOnly From, DateOnly To, IReadOnlyList<AttendanceSummaryDto> People, IReadOnlyList<WorkDayDto> Days);

/// <summary>
/// The sales leaderboard row. Won/lost count deals that reached a won/lost stage inside the period (and are still
/// there); TasksDone counts tasks completed in the period; MessagesSent counts outgoing messages written by the person.
/// </summary>
public record SalesRatingRowDto(
    int Rank,
    string UserId,
    string UserName,
    string? AvatarUrl,
    Role Role,
    int WonCount,
    decimal WonValue,
    int LostCount,
    int NewDeals,
    int? ConversionPercent,
    decimal AverageDeal,
    int TasksDone,
    int TasksOverdue,
    int MessagesSent,
    int WorkedMinutes,
    int LateDays);

public record SalesRatingDto(DateOnly From, DateOnly To, string Currency, IReadOnlyList<SalesRatingRowDto> Rows);

public class UpdateWorkScheduleRequestValidator : AbstractValidator<UpdateWorkScheduleRequest>
{
    public UpdateWorkScheduleRequestValidator()
    {
        RuleFor(x => x.WorkStart).Must(BeTime).WithMessage("workStart must be HH:mm");
        RuleFor(x => x.WorkEnd).Must(BeTime).WithMessage("workEnd must be HH:mm");
        RuleFor(x => x).Must(x => !BeTime(x.WorkStart) || !BeTime(x.WorkEnd) || TimeOnly.Parse(x.WorkEnd) > TimeOnly.Parse(x.WorkStart))
            .WithMessage("workEnd must be after workStart");
        RuleFor(x => x.WorkDays).NotNull().Must(d => d.Count > 0 && d.All(v => v is >= 1 and <= 7)).WithMessage("workDays must hold weekdays 1-7");
        RuleFor(x => x.LateGraceMinutes).InclusiveBetween(0, 240);
    }

    private static bool BeTime(string? v) =>
        v is not null && TimeOnly.TryParseExact(v, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
}

public class StartWorkDayRequestValidator : AbstractValidator<StartWorkDayRequest>
{
    public StartWorkDayRequestValidator()
    {
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90).When(x => x.Latitude is not null);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180).When(x => x.Longitude is not null);
        RuleFor(x => x.Accuracy).GreaterThanOrEqualTo(0).When(x => x.Accuracy is not null);
    }
}

public class EndWorkDayRequestValidator : AbstractValidator<EndWorkDayRequest>
{
    public EndWorkDayRequestValidator()
    {
        RuleFor(x => x.Report).MaximumLength(2000);
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90).When(x => x.Latitude is not null);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180).When(x => x.Longitude is not null);
    }
}
