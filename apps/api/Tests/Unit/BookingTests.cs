using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Online booking: free times from the work schedule and the staff calendars, booking, races, page setup.
// Company zone Asia/Dushanbe (UTC+5); 16 Nov 2026 is a Monday; default schedule 09:00-18:00 Mon-Fri.
public class BookingTests
{
    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        public DateTime Utc { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => new(Utc, TimeSpan.Zero);
    }

    private static DateTime At(int day, int hour, int minute = 0) => new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc).AddHours(-5);
    private static readonly DateOnly Monday = new(2026, 11, 16);

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Aziz { get; }
        public User Bahrom { get; }
        public ManualClock Clock { get; } = new(At(16, 7));
        public BookingsService Service { get; }
        public BookingPageDto Page { get; }
        public string Consult => Page.Services[0].Id;

        public Sut(bool createDeal = false)
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Aziz = Db.Add(new User { CompanyId = Company.Id, Name = "Aziz", Email = "a@acme.tj", Role = Role.Sales });
            Bahrom = Db.Add(new User { CompanyId = Company.Id, Name = "Bahrom", Email = "b@acme.tj", Role = Role.Sales });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, Owner.Id);
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            Service = new BookingsService(Db.Context, Db.TenantContext, notifications, Clock);
            Page = Service.CreateAsync(Company.Id, Role.Owner, Input([Aziz.Id, Bahrom.Id], createDeal)).GetAwaiter().GetResult();
        }

        public Meeting Busy(User u, int day, int fromHour, int toHour) => Db.Add(new Meeting
        {
            CompanyId = Company.Id, Title = "Busy", OrganizerId = u.Id, AttendeeUserIds = [u.Id], StartAt = At(day, fromHour), EndAt = At(day, toHour),
        });

        public Task<BookingConfirmationDto> Book(DateTime start, string? staffId = null, string phone = "+992 90 000 00 01", string? website = null) =>
            Service.BookAsync(Page.PublicKey, new BookRequest(Consult, staffId, start, "Nigina Karimova", phone, null, "First visit", website));

        public void Dispose() => Db.Dispose();
    }

    private static BookingPageInput Input(IReadOnlyList<string> staff, bool createDeal = false) => new(
        "Consultation", "Book a consultation", null, "Dushanbe, Rudaki 10", "#8B1E1E", staff,
        [new BookingServiceInput(null, "Consultation", 60, 150m), new BookingServiceInput(null, "Quick call", 15, null)],
        30, 60, 30, null, null, createDeal, "booking", true);

    [Fact]
    public async Task Slots_FollowTheScheduleStepAndDuration_AndSkipBusyPeople()
    {
        using var s = new Sut();
        s.Busy(s.Aziz, 16, 10, 11);

        var all = await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, Monday, null);
        Assert.Equal(17, all.Count); // 09:00 ... 17:00, every 30 minutes, ending by 18:00
        Assert.Equal("09:00", all[0].Time);
        Assert.Equal(At(16, 9), all[0].Start);
        Assert.Equal("17:00", all[^1].Time);
        Assert.Equal([s.Bahrom.Id], all.Single(x => x.Time == "10:00").StaffIds); // Aziz is in a meeting

        var aziz = await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, Monday, s.Aziz.Id);
        Assert.Equal(14, aziz.Count);
        Assert.DoesNotContain(aziz, x => x.Time is "09:30" or "10:00" or "10:30");
    }

    [Fact]
    public async Task Slots_RespectNoticeWeekendsAndTheBookingWindow()
    {
        using var s = new Sut();
        s.Clock.Utc = At(16, 9, 20); // an hour's notice: nothing before 10:20
        var today = await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, Monday, null);
        Assert.Equal("10:30", today[0].Time);

        Assert.Empty(await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, new DateOnly(2026, 11, 21), null)); // Saturday
        Assert.Empty(await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, Monday.AddDays(-7), null));
        Assert.Empty(await s.Service.SlotsAsync(s.Page.PublicKey, s.Consult, Monday.AddDays(31), null));
        await Assert.ThrowsAsync<NotFoundException>(() => s.Service.SlotsAsync(s.Page.PublicKey, "nope", Monday, null));
    }

    [Fact]
    public async Task Book_CreatesTheContactAndAMeetingForTheLeastBusyPerson_AndTheTimeIsThenGone()
    {
        using var s = new Sut();
        s.Busy(s.Aziz, 16, 15, 16); // Aziz already has a meeting that day; Bahrom is free

        var ok = await s.Book(At(16, 11));
        Assert.Equal("Bahrom", ok.Staff);
        Assert.Equal(At(16, 12), ok.End);
        Assert.Equal("Dushanbe, Rudaki 10", ok.Location);

        var meeting = s.Db.Context.Meetings.Single(m => m.BookingPageId != null);
        Assert.Equal(s.Bahrom.Id, meeting.OrganizerId);
        Assert.Equal("Consultation: Nigina Karimova", meeting.Title);
        Assert.Contains("First visit", meeting.Description);
        var contact = s.Db.Context.Contacts.Single();
        Assert.Equal(contact.Id, meeting.ContactId);
        Assert.Equal("Nigina", contact.FirstName);
        Assert.Contains("booking", contact.Tags);
        Assert.Equal(s.Bahrom.Id, contact.OwnerId);
        Assert.Single(s.Db.Context.Notifications.Where(n => n.UserId == s.Bahrom.Id && n.Type == NotificationType.BookingCreated));

        // Bahrom is now busy at 11:00; Aziz still free. Asking for Bahrom again fails.
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Book(At(16, 11), s.Bahrom.Id));
        Assert.Equal("slot_taken", ex.Code);
        var second = await s.Book(At(16, 11), phone: "+992 93 111 22 33");
        Assert.Equal("Aziz", second.Staff);
        await Assert.ThrowsAsync<CodedAppException>(() => s.Book(At(16, 11), phone: "+992 93 111 22 44")); // nobody left
        Assert.Equal(2, (await s.Service.BookingsAsync(s.Company.Id, s.Page.Id)).Count);
    }

    [Fact]
    public async Task Book_ReusesTheContactByPhone_OpensADealAtThePrice_AndIgnoresBots()
    {
        using var s = new Sut(createDeal: true);
        var existing = s.Db.Add(new Contact { CompanyId = s.Company.Id, FirstName = "Nigina", Phone = "992900000001" });

        await s.Book(At(16, 9), website: "http://spam");
        Assert.Empty(s.Db.Context.Meetings);

        await s.Book(At(16, 9));
        Assert.Single(s.Db.Context.Contacts);
        var meeting = s.Db.Context.Meetings.Single();
        Assert.Equal(existing.Id, meeting.ContactId);
        var deal = s.Db.Context.Deals.Single();
        Assert.Equal(150m, deal.Value);
        Assert.Equal(deal.Id, meeting.DealId);
    }

    [Fact]
    public async Task Book_StartMustBeAFreeSlot()
    {
        using var s = new Sut();
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Book(At(16, 9, 10))); // not on the 30-minute grid
        Assert.Equal("slot_taken", ex.Code);
        await Assert.ThrowsAsync<CodedAppException>(() => s.Book(At(21, 10))); // Saturday
    }

    [Fact]
    public async Task PublicPage_ListsWorkingDaysAndStaff_AndHidesInactivePages()
    {
        using var s = new Sut();
        var page = await s.Service.GetPublicAsync(s.Page.PublicKey);
        Assert.Equal("Acme", page.CompanyName);
        Assert.Equal(["Aziz", "Bahrom"], page.Staff.Select(x => x.Name));
        Assert.Equal(Monday, page.Days[0]);
        Assert.DoesNotContain(page.Days, d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        Assert.Equal(2, page.Services.Count);

        // In the evening (17:30, an hour of notice, the shortest service 15 min) today is no longer offered.
        s.Clock.Utc = At(16, 17, 30);
        Assert.Equal(Monday.AddDays(1), (await s.Service.GetPublicAsync(s.Page.PublicKey)).Days[0]);
        s.Clock.Utc = At(16, 16, 30);
        Assert.Equal(Monday, (await s.Service.GetPublicAsync(s.Page.PublicKey)).Days[0]); // 16:30 + 1 h notice + 15 min = 17:45, before 18:00

        await s.Service.UpdateAsync(s.Company.Id, Role.Admin, s.Page.Id, Input([s.Aziz.Id]) with { IsActive = false });
        await Assert.ThrowsAsync<NotFoundException>(() => s.Service.GetPublicAsync(s.Page.PublicKey));
    }

    [Fact]
    public async Task Setup_OnlyManagersEdit_StaffMustBeColleagues_ServicesKeepTheirIds()
    {
        using var s = new Sut();
        await Assert.ThrowsAsync<ForbiddenException>(() => s.Service.CreateAsync(s.Company.Id, Role.Sales, Input([s.Aziz.Id])));
        await Assert.ThrowsAsync<NotFoundException>(() => s.Service.CreateAsync(s.Company.Id, Role.Owner, Input(["stranger"])));

        var keep = s.Page.Services[0];
        var updated = await s.Service.UpdateAsync(s.Company.Id, Role.Owner, s.Page.Id, Input([s.Aziz.Id]) with
        {
            Services = [new BookingServiceInput(keep.Id, "Long consultation", 90, 200m)],
            DayStart = "10:00",
            DayEnd = "14:00",
        });
        var service = Assert.Single(updated.Services);
        Assert.Equal(keep.Id, service.Id);
        Assert.Equal(90, service.DurationMinutes);
        Assert.Equal("10:00", updated.DayStart);
        Assert.Single(s.Db.Context.BookingServices.AsNoTracking());

        var slots = await s.Service.SlotsAsync(s.Page.PublicKey, keep.Id, Monday, null);
        Assert.Equal("10:00", slots[0].Time);
        Assert.Equal("12:30", slots[^1].Time); // 12:30 + 90 min = 14:00
    }

    [Fact]
    public void Validators_CatchBadSetupAndBookings()
    {
        var v = new BookingPageInputValidator();
        Assert.False(v.Validate(Input([])).IsValid);
        Assert.False(v.Validate(Input(["a"]) with { SlotMinutes = 7 }).IsValid);
        Assert.False(v.Validate(Input(["a"]) with { DayStart = "15:00", DayEnd = "10:00" }).IsValid);
        Assert.True(v.Validate(Input(["a"])).IsValid);
        Assert.False(new BookRequestValidator().Validate(new BookRequest("s", null, DateTime.UtcNow, "A", "call me", null, null, null)).IsValid);
    }
}
