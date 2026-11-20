using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Online booking. A page lists services (with a duration) and the people who take them; a client opens it without
/// logging in, sees the free times of a day and books one. Free time = inside the work hours (the company schedule,
/// optionally narrowed by the page), at least MinNotice from now, not overlapping any of that person's calendar
/// meetings. A booking finds or creates the contact, becomes a meeting in that person's calendar (and optionally a
/// deal), and notifies them. Two clients racing for the same time: the later booking is undone and told the slot is gone.
/// </summary>
public class BookingsService(IAppDbContext db, ICurrentTenantContext tenant, INotificationService notifications, TimeProvider clock)
{
    private static readonly Role[] Editors = [Role.Owner, Role.Admin, Role.Manager];

    // ---- management ----

    public async Task<IReadOnlyList<BookingPageDto>> ListAsync(string companyId, CancellationToken ct = default)
    {
        var pages = await db.BookingPages.Include(p => p.Services).Where(p => p.CompanyId == companyId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        var now = Now();
        var ids = pages.Select(p => p.Id).ToList();
        var upcoming = await db.Meetings
            .Where(m => m.BookingPageId != null && ids.Contains(m.BookingPageId) && m.Status == MeetingStatus.Scheduled && m.StartAt >= now)
            .GroupBy(m => m.BookingPageId!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return pages.Select(p => ToDto(p, upcoming.GetValueOrDefault(p.Id))).ToList();
    }

    public async Task<BookingPageDto> CreateAsync(string companyId, Role? role, BookingPageInput input, CancellationToken ct = default)
    {
        EnsureEditor(role);
        var page = new BookingPage { CompanyId = companyId, PublicKey = NewKey() };
        await ApplyAsync(companyId, page, input, ct);
        db.BookingPages.Add(page);
        await db.SaveChangesAsync(ct);
        return ToDto(page, 0);
    }

    public async Task<BookingPageDto> UpdateAsync(string companyId, Role? role, string id, BookingPageInput input, CancellationToken ct = default)
    {
        EnsureEditor(role);
        var page = await FindAsync(companyId, id, ct);
        await ApplyAsync(companyId, page, input, ct);
        page.UpdatedAt = Now();
        await db.SaveChangesAsync(ct);
        return (await ListAsync(companyId, ct)).First(p => p.Id == id);
    }

    public async Task RemoveAsync(string companyId, Role? role, string id, CancellationToken ct = default)
    {
        EnsureEditor(role);
        db.BookingPages.Remove(await FindAsync(companyId, id, ct)); // meetings stay; their page link is cleared
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<BookingDto>> BookingsAsync(string companyId, string pageId, CancellationToken ct = default)
    {
        await FindAsync(companyId, pageId, ct);
        var from = Now().AddDays(-1);
        return await db.Meetings
            .Where(m => m.CompanyId == companyId && m.BookingPageId == pageId && m.StartAt >= from)
            .OrderBy(m => m.StartAt).Take(200)
            .Select(m => new BookingDto(m.Id, m.Title, m.StartAt, m.EndAt, m.OrganizerId, m.Organizer.Name, m.ContactId,
                m.Contact != null ? (m.Contact.FirstName + " " + (m.Contact.LastName ?? "")).Trim() : null,
                m.Contact != null ? m.Contact.Phone : null, m.Status.ToString()))
            .ToListAsync(ct);
    }

    // ---- public ----

    public async Task<PublicBookingPageDto> GetPublicAsync(string key, CancellationToken ct = default)
    {
        var page = await ActivePageAsync(key, ct);
        var (settings, zone, tz) = await ScheduleAsync(page.CompanyId, ct);
        var company = await db.Companies.Where(c => c.Id == page.CompanyId).Select(c => c.Name).FirstAsync(ct);
        var staff = await db.Users.IgnoreQueryFilters()
            .Where(u => u.CompanyId == page.CompanyId && page.StaffUserIds.Contains(u.Id) && u.Status == UserStatus.Active)
            .OrderBy(u => u.Name).Select(u => new PublicStaffDto(u.Id, u.Name)).ToListAsync(ct);
        var today = Today(zone);
        var days = Enumerable.Range(0, page.MaxDaysAhead + 1).Select(today.AddDays).Where(d => AttendanceService.IsWorkday(settings, d)).Take(60).ToList();

        // Today is offered only while even the shortest service can still start (after the notice) before closing time,
        // so a client opening the page in the evening does not land on an empty day.
        if (days.FirstOrDefault() == today && page.Services.Count > 0)
        {
            var closes = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(today.ToDateTime(page.DayEnd ?? settings.WorkEnd), DateTimeKind.Unspecified), zone);
            if (Now().AddMinutes(page.MinNoticeMinutes + page.Services.Min(s => s.DurationMinutes)) > closes)
            {
                days.RemoveAt(0);
            }
        }
        return new PublicBookingPageDto(page.Title, page.Description, page.Location, page.Color, company, tz,
            page.Services.OrderBy(s => s.SortOrder).Select(ToDto).ToList(), staff, days);
    }

    public async Task<IReadOnlyList<BookingSlotDto>> SlotsAsync(string key, string serviceId, DateOnly date, string? staffId, CancellationToken ct = default)
    {
        var page = await ActivePageAsync(key, ct);
        var service = page.Services.FirstOrDefault(s => s.Id == serviceId) ?? throw new NotFoundException("Service not found");
        return await FreeSlotsAsync(page, service, date, staffId, ct);
    }

    public async Task<BookingConfirmationDto> BookAsync(string key, BookRequest request, CancellationToken ct = default)
    {
        var page = await ActivePageAsync(key, ct);
        var service = page.Services.FirstOrDefault(s => s.Id == request.ServiceId) ?? throw new NotFoundException("Service not found");
        var start = DateTime.SpecifyKind(request.Start, DateTimeKind.Utc);
        var end = start.AddMinutes(service.DurationMinutes);

        // A bot filled the hidden field: answer as if it worked, book nothing.
        if (!string.IsNullOrWhiteSpace(request.Website))
        {
            return new BookingConfirmationDto(start, end, service.Name, string.Empty, page.Location);
        }

        tenant.Set(page.CompanyId, Role.Owner, null);
        var (_, zone, _) = await ScheduleAsync(page.CompanyId, ct);
        var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, zone));
        var slot = (await FreeSlotsAsync(page, service, localDate, request.StaffId, ct)).FirstOrDefault(s => s.Start == start)
            ?? throw new CodedAppException("slot_taken", "This time is no longer free. Please pick another one.", 409);

        // The person asked for, else whoever is free with the fewest bookings that day.
        var staffId = request.StaffId is not null && slot.StaffIds.Contains(request.StaffId)
            ? request.StaffId
            : await LeastBusyAsync(page.CompanyId, slot.StaffIds, start, zone, ct);
        var staffName = await db.Users.IgnoreQueryFilters().Where(u => u.Id == staffId).Select(u => u.Name).FirstAsync(ct);

        var name = request.Name.Trim();
        var phone = request.Phone.Trim();
        var email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant();
        var contact = await WebFormsService.FindContactAsync(db, page.CompanyId, phone, email, ct);
        if (contact is null)
        {
            var parts = name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            contact = new Contact
            {
                CompanyId = page.CompanyId,
                FirstName = parts.Length > 0 ? parts[0] : name,
                LastName = parts.Length > 1 ? parts[1] : null,
                Phone = phone,
                Email = email,
                OwnerId = staffId,
            };
            db.Contacts.Add(contact);
        }
        else
        {
            contact.Phone ??= phone;
            contact.Email ??= email;
            contact.OwnerId ??= staffId;
        }

        if (!string.IsNullOrWhiteSpace(page.Tag) && !contact.Tags.Contains(page.Tag, StringComparer.OrdinalIgnoreCase))
        {
            contact.Tags = [.. contact.Tags, page.Tag];
        }

        Deal? deal = null;
        if (page.CreateDeal)
        {
            var pipeline = await PipelineSupport.EnsureDefaultAsync(db, page.CompanyId, ct);
            var stage = PipelineSupport.Ordered(pipeline).FirstOrDefault(s => s.Type == PipelineStageType.Open);
            if (stage is not null)
            {
                deal = new Deal { CompanyId = page.CompanyId, ContactId = contact.Id, Title = $"{service.Name}: {name}", OwnerId = staffId, Value = service.Price ?? 0 };
                PipelineSupport.MoveDeal(db, deal, pipeline, stage, null, null);
                db.Deals.Add(deal);
            }
        }

        var meeting = new Meeting
        {
            CompanyId = page.CompanyId,
            ContactId = contact.Id,
            DealId = deal?.Id,
            Title = $"{service.Name}: {name}",
            Description = Details(phone, email, request.Comment),
            StartAt = start,
            EndAt = end,
            Location = page.Location,
            OrganizerId = staffId,
            AttendeeUserIds = [staffId],
            BookingPageId = page.Id,
        };
        db.Meetings.Add(meeting);
        await db.SaveChangesAsync(ct);

        // Someone else took the same person and time between our check and our save: the earlier booking wins.
        var clash = await db.Meetings.IgnoreQueryFilters()
            .Where(m => m.CompanyId == page.CompanyId && m.Id != meeting.Id && m.Status != MeetingStatus.Cancelled
                && m.StartAt < end && m.EndAt > start
                && (m.CreatedAt < meeting.CreatedAt || (m.CreatedAt == meeting.CreatedAt && string.Compare(m.Id, meeting.Id) < 0)))
            .Select(m => new { m.OrganizerId, m.AttendeeUserIds })
            .ToListAsync(ct);
        if (clash.Any(m => m.OrganizerId == staffId || m.AttendeeUserIds.Contains(staffId)))
        {
            db.Meetings.Remove(meeting);
            if (deal is not null)
            {
                db.Deals.Remove(deal);
            }

            await db.SaveChangesAsync(ct);
            throw new CodedAppException("slot_taken", "This time is no longer free. Please pick another one.", 409);
        }

        var local = TimeZoneInfo.ConvertTimeFromUtc(start, zone);
        await notifications.NotifyAsync(page.CompanyId, staffId, NotificationType.BookingCreated,
            $"{service.Name}: {name}", local.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) + $" · {phone}",
            nameof(Meeting), meeting.Id, ct);

        return new BookingConfirmationDto(start, end, service.Name, staffName, page.Location);
    }

    // ---- availability ----

    private async Task<IReadOnlyList<BookingSlotDto>> FreeSlotsAsync(BookingPage page, BookingService service, DateOnly date, string? staffId, CancellationToken ct)
    {
        var (settings, zone, _) = await ScheduleAsync(page.CompanyId, ct);
        var today = Today(zone);
        if (date < today || date > today.AddDays(page.MaxDaysAhead) || !AttendanceService.IsWorkday(settings, date))
        {
            return [];
        }

        var staff = staffId is null ? page.StaffUserIds.ToList() : page.StaffUserIds.Where(s => s == staffId).ToList();
        if (staff.Count == 0)
        {
            return [];
        }

        var dayStart = page.DayStart ?? settings.WorkStart;
        var dayEnd = page.DayEnd ?? settings.WorkEnd;
        DateTime Utc(TimeOnly t) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.ToDateTime(t), DateTimeKind.Unspecified), zone);
        var fromUtc = Utc(dayStart);
        var toUtc = Utc(dayEnd);

        var busy = await db.Meetings.IgnoreQueryFilters()
            .Where(m => m.CompanyId == page.CompanyId && m.Status != MeetingStatus.Cancelled && m.StartAt < toUtc && m.EndAt > fromUtc)
            .Select(m => new { m.StartAt, m.EndAt, m.OrganizerId, m.AttendeeUserIds })
            .ToListAsync(ct);
        var busyBy = staff.ToDictionary(s => s, s => busy.Where(m => m.OrganizerId == s || m.AttendeeUserIds.Contains(s)).Select(m => (m.StartAt, m.EndAt)).ToList());

        var earliest = Now().AddMinutes(page.MinNoticeMinutes);
        var slots = new List<BookingSlotDto>();
        for (var t = dayStart; ; t = t.AddMinutes(page.SlotMinutes))
        {
            var start = Utc(t);
            var end = start.AddMinutes(service.DurationMinutes);
            if (end > toUtc || t < dayStart)
            {
                break; // past the end of the day (or TimeOnly wrapped past midnight)
            }

            if (start >= earliest)
            {
                var free = staff.Where(s => !busyBy[s].Any(b => b.StartAt < end && b.EndAt > start)).ToList();
                if (free.Count > 0)
                {
                    slots.Add(new BookingSlotDto(start, t.ToString("HH:mm", CultureInfo.InvariantCulture), free));
                }
            }

            if (t.AddMinutes(page.SlotMinutes) <= t)
            {
                break;
            }
        }

        return slots;
    }

    private async Task<string> LeastBusyAsync(string companyId, IReadOnlyList<string> staff, DateTime start, TimeZoneInfo zone, CancellationToken ct)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(start, zone).Date;
        var from = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
        var to = from.AddDays(1);
        var meetings = await db.Meetings.IgnoreQueryFilters()
            .Where(m => m.CompanyId == companyId && m.Status != MeetingStatus.Cancelled && m.StartAt >= from && m.StartAt < to)
            .Select(m => m.OrganizerId).ToListAsync(ct);
        return staff.OrderBy(s => meetings.Count(m => m == s)).ThenBy(s => s, StringComparer.Ordinal).First();
    }

    // ---- helpers ----

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;

    private DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Now(), zone));

    private async Task<(CompanySettings Settings, TimeZoneInfo Zone, string Tz)> ScheduleAsync(string companyId, CancellationToken ct)
    {
        var settings = await db.CompanySettings.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(c => c.CompanyId == companyId, ct)
            ?? new CompanySettings { CompanyId = companyId };
        var tz = await db.Companies.Where(c => c.Id == companyId).Select(c => c.Timezone).FirstOrDefaultAsync(ct) ?? "Asia/Dushanbe";
        return (settings, WorkflowCron.Zone(tz), tz);
    }

    private static string Details(string phone, string? email, string? comment)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(comment))
        {
            sb.AppendLine(comment.Trim()).AppendLine();
        }

        sb.Append("Phone: ").AppendLine(phone);
        if (email is not null)
        {
            sb.Append("Email: ").AppendLine(email);
        }

        return sb.ToString().Trim();
    }

    private async Task<BookingPage> ActivePageAsync(string key, CancellationToken ct) =>
        await db.BookingPages.IgnoreQueryFilters().Include(p => p.Services).FirstOrDefaultAsync(p => p.PublicKey == key && p.IsActive, ct)
            ?? throw new NotFoundException("Booking page not found");

    private async Task<BookingPage> FindAsync(string companyId, string id, CancellationToken ct) =>
        await db.BookingPages.Include(p => p.Services).FirstOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId, ct)
            ?? throw new NotFoundException("Booking page not found");

    private async Task ApplyAsync(string companyId, BookingPage page, BookingPageInput input, CancellationToken ct)
    {
        var staff = input.StaffUserIds.Distinct().ToList();
        var known = await db.Users.Where(u => u.CompanyId == companyId && staff.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct);
        if (known.Count != staff.Count)
        {
            throw new NotFoundException("User not found");
        }

        page.Name = input.Name.Trim();
        page.Title = input.Title.Trim();
        page.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        page.Location = string.IsNullOrWhiteSpace(input.Location) ? null : input.Location.Trim();
        page.Color = input.Color;
        page.StaffUserIds = staff;
        page.SlotMinutes = input.SlotMinutes;
        page.MinNoticeMinutes = input.MinNoticeMinutes;
        page.MaxDaysAhead = input.MaxDaysAhead;
        page.DayStart = input.DayStart is null ? null : TimeOnly.ParseExact(input.DayStart, "HH:mm", CultureInfo.InvariantCulture);
        page.DayEnd = input.DayEnd is null ? null : TimeOnly.ParseExact(input.DayEnd, "HH:mm", CultureInfo.InvariantCulture);
        page.CreateDeal = input.CreateDeal;
        page.Tag = string.IsNullOrWhiteSpace(input.Tag) ? null : input.Tag.Trim();
        page.IsActive = input.IsActive;

        // Services: update the ones that keep their id, add new ones, drop the rest.
        var keep = input.Services.Where(s => s.Id is not null).Select(s => s.Id!).ToHashSet();
        foreach (var gone in page.Services.Where(s => !keep.Contains(s.Id)).ToList())
        {
            page.Services.Remove(gone);
            db.BookingServices.Remove(gone);
        }

        for (var i = 0; i < input.Services.Count; i++)
        {
            var s = input.Services[i];
            var row = s.Id is null ? null : page.Services.FirstOrDefault(x => x.Id == s.Id);
            if (row is null)
            {
                row = new BookingService { BookingPageId = page.Id };
                page.Services.Add(row);
            }

            row.Name = s.Name.Trim();
            row.DurationMinutes = s.DurationMinutes;
            row.Price = s.Price;
            row.SortOrder = i;
        }
    }

    private static void EnsureEditor(Role? role)
    {
        if (role is not { } r || !Editors.Contains(r))
        {
            throw new ForbiddenException("Only Owner/Admin/Manager can manage booking pages");
        }
    }

    private static string NewKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static BookingServiceDto ToDto(BookingService s) => new(s.Id, s.Name, s.DurationMinutes, s.Price);

    private static BookingPageDto ToDto(BookingPage p, int upcoming) => new(
        p.Id, p.Name, p.PublicKey, p.Title, p.Description, p.Location, p.Color, p.StaffUserIds,
        p.Services.OrderBy(s => s.SortOrder).Select(ToDto).ToList(), p.SlotMinutes, p.MinNoticeMinutes, p.MaxDaysAhead,
        p.DayStart?.ToString("HH:mm", CultureInfo.InvariantCulture), p.DayEnd?.ToString("HH:mm", CultureInfo.InvariantCulture),
        p.CreateDeal, p.Tag, p.IsActive, upcoming, p.CreatedAt);
}
