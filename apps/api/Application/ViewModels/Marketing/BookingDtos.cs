using FluentValidation;

namespace BusinessOS.Application.ViewModels.Marketing;

public record BookingServiceInput(string? Id, string Name, int DurationMinutes, decimal? Price);

/// <summary>DayStart / DayEnd ("HH:mm") narrow the company work hours for this page; null keeps them.</summary>
public record BookingPageInput(
    string Name,
    string Title,
    string? Description,
    string? Location,
    string Color,
    IReadOnlyList<string> StaffUserIds,
    IReadOnlyList<BookingServiceInput> Services,
    int SlotMinutes,
    int MinNoticeMinutes,
    int MaxDaysAhead,
    string? DayStart,
    string? DayEnd,
    bool CreateDeal,
    string? Tag,
    bool IsActive);

public record BookingServiceDto(string Id, string Name, int DurationMinutes, decimal? Price);

public record BookingPageDto(
    string Id,
    string Name,
    string PublicKey,
    string Title,
    string? Description,
    string? Location,
    string Color,
    IReadOnlyList<string> StaffUserIds,
    IReadOnlyList<BookingServiceDto> Services,
    int SlotMinutes,
    int MinNoticeMinutes,
    int MaxDaysAhead,
    string? DayStart,
    string? DayEnd,
    bool CreateDeal,
    string? Tag,
    bool IsActive,
    int UpcomingBookings,
    DateTime CreatedAt);

/// <summary>A booking as the team sees it: the calendar meeting it became.</summary>
public record BookingDto(string MeetingId, string Title, DateTime StartAt, DateTime EndAt, string StaffId, string? StaffName, string? ContactId, string? ContactName, string? Phone, string Status);

// ---- public ----

public record PublicStaffDto(string Id, string Name);

public record PublicBookingPageDto(
    string Title,
    string? Description,
    string? Location,
    string Color,
    string CompanyName,
    string Timezone,
    IReadOnlyList<BookingServiceDto> Services,
    IReadOnlyList<PublicStaffDto> Staff,
    /// <summary>Local dates (yyyy-MM-dd) that are working days within the booking window.</summary>
    IReadOnlyList<DateOnly> Days);

/// <summary>Start in UTC; Time is the local "HH:mm" for display; StaffIds are the people free then.</summary>
public record BookingSlotDto(DateTime Start, string Time, IReadOnlyList<string> StaffIds);

public record BookRequest(
    string ServiceId,
    string? StaffId,
    DateTime Start,
    string Name,
    string Phone,
    string? Email,
    string? Comment,
    string? Website);

public record BookingConfirmationDto(DateTime Start, DateTime End, string Service, string Staff, string? Location);

public class BookingPageInputValidator : AbstractValidator<BookingPageInput>
{
    private static readonly int[] Steps = [10, 15, 20, 30, 45, 60, 90, 120];

    public BookingPageInputValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Description).MaximumLength(1000);
        RuleFor(x => x.Location).MaximumLength(300);
        RuleFor(x => x.Color).Matches("^#[0-9A-Fa-f]{6}$");
        RuleFor(x => x.StaffUserIds).NotNull().Must(s => s.Count is >= 1 and <= 50).WithMessage("Pick at least one person who takes bookings");
        RuleFor(x => x.Services).NotNull().Must(s => s.Count is >= 1 and <= 50).WithMessage("Add at least one service");
        RuleForEach(x => x.Services).ChildRules(s =>
        {
            s.RuleFor(v => v.Name).NotEmpty().MaximumLength(200);
            s.RuleFor(v => v.DurationMinutes).InclusiveBetween(5, 480);
            s.RuleFor(v => v.Price).GreaterThanOrEqualTo(0).When(v => v.Price is not null);
        });
        RuleFor(x => x.SlotMinutes).Must(v => Steps.Contains(v)).WithMessage("slotMinutes must be one of 10, 15, 20, 30, 45, 60, 90, 120");
        RuleFor(x => x.MinNoticeMinutes).InclusiveBetween(0, 7 * 24 * 60);
        RuleFor(x => x.MaxDaysAhead).InclusiveBetween(1, 180);
        RuleFor(x => x.DayStart).Must(BeTime).When(x => x.DayStart is not null).WithMessage("dayStart must be HH:mm");
        RuleFor(x => x.DayEnd).Must(BeTime).When(x => x.DayEnd is not null).WithMessage("dayEnd must be HH:mm");
        RuleFor(x => x).Must(x => x.DayStart is null || x.DayEnd is null || !BeTime(x.DayStart) || !BeTime(x.DayEnd) || string.CompareOrdinal(x.DayStart, x.DayEnd) < 0)
            .WithMessage("dayEnd must be after dayStart");
        RuleFor(x => x.Tag).MaximumLength(50);
    }

    private static bool BeTime(string? v) =>
        v is not null && TimeOnly.TryParseExact(v, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
}

public class BookRequestValidator : AbstractValidator<BookRequest>
{
    public BookRequestValidator()
    {
        RuleFor(x => x.ServiceId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Phone).NotEmpty().MaximumLength(30).Matches(@"^[+\d\s()\-]{7,30}$").WithMessage("Invalid phone number");
        RuleFor(x => x.Email).MaximumLength(200).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Comment).MaximumLength(1000);
    }
}
