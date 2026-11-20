using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Attendance;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// Work-day check-in/out, lateness, breaks, the team report and the sales leaderboard.
// Company zone is Asia/Dushanbe (UTC+5); 16 Nov 2026 is a Monday.
public class AttendanceTests
{
    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        public DateTime Utc { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => new(Utc, TimeSpan.Zero);
    }

    // Local Dushanbe wall time -> UTC.
    private static DateTime At(int day, int hour, int minute = 0) => new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc).AddHours(-5);

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Farrukh { get; }
        public User Nigina { get; }
        public ManualClock Clock { get; } = new(At(16, 8, 55));
        public AttendanceService Attendance { get; }
        public SalesRatingService Rating { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner, CreatedAt = At(1, 9) });
            Farrukh = Db.Add(new User { CompanyId = Company.Id, Name = "Farrukh", Email = "f@acme.tj", Role = Role.Sales, CreatedAt = At(1, 9) });
            Nigina = Db.Add(new User { CompanyId = Company.Id, Name = "Nigina", Email = "n@acme.tj", Role = Role.Sales, CreatedAt = At(17, 8) });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, Owner.Id);
            Attendance = new AttendanceService(Db.Context, Clock);
            Rating = new SalesRatingService(Db.Context, Attendance, Clock);
        }

        public Task<MyWorkDayDto> Start(User u, DateTime utc)
        {
            Clock.Utc = utc;
            return Attendance.StartAsync(Company.Id, u.Id, new StartWorkDayRequest(38.56, 68.78, 20));
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task OnTime_WithinGrace_And_Late()
    {
        using var s = new Sut();
        var onTime = await s.Start(s.Farrukh, At(16, 9, 8));
        Assert.Equal(0, onTime.Today!.LateMinutes);
        Assert.Equal("working", onTime.Today.Status);
        Assert.Equal(38.56, onTime.Today.StartLatitude);
        Assert.True(onTime.IsWorkday);

        var late = await s.Start(s.Nigina, At(16, 9, 25));
        Assert.Equal(25, late.Today!.LateMinutes);
    }

    [Fact]
    public async Task Weekend_IsNeverLate()
    {
        using var s = new Sut();
        var day = await s.Start(s.Farrukh, At(21, 11, 0)); // Saturday
        Assert.False(day.IsWorkday);
        Assert.Equal(0, day.Today!.LateMinutes);
    }

    [Fact]
    public async Task StartingTwice_IsRefused()
    {
        using var s = new Sut();
        await s.Start(s.Farrukh, At(16, 9, 0));
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Start(s.Farrukh, At(16, 10, 0)));
        Assert.Equal("workday_already_started", ex.Code);
        Assert.Equal(409, ex.StatusCode);
    }

    [Fact]
    public async Task Breaks_AreNotWorkTime_AndAReturnAfterFinishingCountsAsABreak()
    {
        using var s = new Sut();
        await s.Start(s.Farrukh, At(16, 9, 0));

        s.Clock.Utc = At(16, 13, 0);
        var paused = await s.Attendance.PauseAsync(s.Company.Id, s.Farrukh.Id);
        Assert.Equal("paused", paused.Today!.Status);
        await Assert.ThrowsAsync<CodedAppException>(() => s.Attendance.PauseAsync(s.Company.Id, s.Farrukh.Id));

        s.Clock.Utc = At(16, 13, 45);
        Assert.Equal(240, (await s.Attendance.GetMineAsync(s.Company.Id, s.Farrukh.Id)).Today!.WorkedMinutes);
        await s.Attendance.ResumeAsync(s.Company.Id, s.Farrukh.Id);

        s.Clock.Utc = At(16, 18, 0);
        var ended = await s.Attendance.EndAsync(s.Company.Id, s.Farrukh.Id, new EndWorkDayRequest("  Called 12 clients  ", null, null));
        Assert.Equal("finished", ended.Today!.Status);
        Assert.Equal(45, ended.Today.BreakMinutes);
        Assert.Equal(9 * 60 - 45, ended.Today.WorkedMinutes);
        Assert.Equal("Called 12 clients", ended.Today.Report);

        // Back at 19:00 for an hour.
        var reopened = await s.Start(s.Farrukh, At(16, 19, 0));
        Assert.Equal("working", reopened.Today!.Status);
        Assert.Equal(105, reopened.Today.BreakMinutes);
        s.Clock.Utc = At(16, 20, 0);
        var final = await s.Attendance.EndAsync(s.Company.Id, s.Farrukh.Id, new EndWorkDayRequest(null, null, null));
        Assert.Equal(9 * 60 - 45 + 60, final.Today!.WorkedMinutes);
        Assert.Equal("Called 12 clients", final.Today.Report);
        Assert.Single(s.Db.Context.WorkDays);
    }

    [Fact]
    public async Task NotStarted_CannotPauseOrEnd()
    {
        using var s = new Sut();
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Attendance.EndAsync(s.Company.Id, s.Farrukh.Id, new EndWorkDayRequest(null, null, null)));
        Assert.Equal("workday_not_started", ex.Code);
    }

    [Fact]
    public async Task ForgottenDay_IsClosedAtTheScheduledEnd_WhenTheNextOneStarts()
    {
        using var s = new Sut();
        await s.Start(s.Farrukh, At(16, 9, 0));
        s.Clock.Utc = At(16, 12, 0);
        await s.Attendance.PauseAsync(s.Company.Id, s.Farrukh.Id);

        await s.Start(s.Farrukh, At(17, 9, 0));

        var monday = s.Db.Context.WorkDays.Single(w => w.Date == new DateOnly(2026, 11, 16));
        Assert.True(monday.AutoClosed);
        Assert.Equal(At(16, 18, 0), monday.EndedAt);
        Assert.Null(monday.PausedAt);
        Assert.Equal(360, monday.BreakMinutes);
    }

    [Fact]
    public async Task Report_Team_ForManagers_OwnDaysOnlyForOthers()
    {
        using var s = new Sut();
        await s.Start(s.Farrukh, At(16, 9, 0));
        await s.Start(s.Farrukh, At(17, 9, 30));
        await s.Start(s.Nigina, At(17, 8, 50));
        s.Clock.Utc = At(18, 12, 0); // Wednesday noon

        var team = await s.Attendance.ReportAsync(s.Company.Id, s.Owner.Id, Role.Owner, new DateOnly(2026, 11, 16), new DateOnly(2026, 11, 20), null, null);
        var f = team.People.Single(p => p.UserId == s.Farrukh.Id);
        Assert.Equal(3, f.ExpectedDays); // Mon-Wed so far
        Assert.Equal(2, f.DaysWorked);
        Assert.Equal(1, f.MissedDays);
        Assert.Equal(1, f.LateDays);
        Assert.Equal(30, f.LateMinutes);
        Assert.Equal("09:15", f.AverageStart);
        Assert.Equal(1, f.AutoClosedDays);
        Assert.Equal(3, team.Days.Count);
        Assert.Equal(3, team.People.Count);

        var mine = await s.Attendance.ReportAsync(s.Company.Id, s.Nigina.Id, Role.Sales, null, null, null, null);
        Assert.Equal(s.Nigina.Id, Assert.Single(mine.People).UserId);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            s.Attendance.ReportAsync(s.Company.Id, s.Nigina.Id, Role.Sales, null, null, s.Farrukh.Id, null));
    }

    [Fact]
    public async Task Absences_CountFromTheFirstTrackedDay_AndFromWhenThePersonJoined()
    {
        using var s = new Sut();
        // Nothing tracked yet: nobody is absent.
        s.Clock.Utc = At(18, 12, 0);
        var before = await s.Attendance.ReportAsync(s.Company.Id, s.Owner.Id, Role.Owner, new DateOnly(2026, 11, 1), null, null, null);
        Assert.All(before.People, p => Assert.Equal(0, p.MissedDays));

        // The company starts on Tuesday 17th; Nigina joined that day, Farrukh long before.
        await s.Start(s.Owner, At(17, 9, 0));
        s.Clock.Utc = At(19, 12, 0); // Thursday
        var report = await s.Attendance.ReportAsync(s.Company.Id, s.Owner.Id, Role.Owner, new DateOnly(2026, 11, 1), null, null, null);
        Assert.Equal(3, report.People.Single(p => p.UserId == s.Farrukh.Id).ExpectedDays); // Tue, Wed, Thu
        Assert.Equal(3, report.People.Single(p => p.UserId == s.Farrukh.Id).MissedDays);
        Assert.Equal(2, report.People.Single(p => p.UserId == s.Owner.Id).MissedDays);
        Assert.Equal(3, report.People.Single(p => p.UserId == s.Nigina.Id).ExpectedDays);
    }

    [Fact]
    public async Task Schedule_OnlyOwnerOrAdmin_DrivesLateness()
    {
        using var s = new Sut();
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            s.Attendance.UpdateScheduleAsync(s.Company.Id, Role.Sales, new UpdateWorkScheduleRequest("08:00", "17:00", [1, 2, 3, 4, 5, 6], 0)));

        var schedule = await s.Attendance.UpdateScheduleAsync(s.Company.Id, Role.Admin, new UpdateWorkScheduleRequest("08:00", "17:00", [1, 2, 3, 4, 5, 6], 0));
        Assert.Equal("08:00", schedule.WorkStart);
        Assert.Equal([1, 2, 3, 4, 5, 6], schedule.WorkDays);

        var sat = await s.Start(s.Farrukh, At(21, 8, 5));
        Assert.True(sat.IsWorkday);
        Assert.Equal(5, sat.Today!.LateMinutes);
    }

    [Fact]
    public void ScheduleValidator_RejectsBadInput()
    {
        var v = new UpdateWorkScheduleRequestValidator();
        Assert.False(v.Validate(new UpdateWorkScheduleRequest("18:00", "09:00", [1], 10)).IsValid);
        Assert.False(v.Validate(new UpdateWorkScheduleRequest("9am", "18:00", [1], 10)).IsValid);
        Assert.False(v.Validate(new UpdateWorkScheduleRequest("09:00", "18:00", [0, 8], 10)).IsValid);
        Assert.True(v.Validate(new UpdateWorkScheduleRequest("09:00", "18:00", [1, 2, 3, 4, 5], 10)).IsValid);
    }

    [Fact]
    public async Task Rating_CountsWhatWasWonInThePeriod_AndRanksByValue()
    {
        using var s = new Sut();
        var pipeline = await PipelineSupport.EnsureDefaultAsync(s.Db.Context, s.Company.Id, CancellationToken.None);
        var stages = PipelineSupport.Ordered(pipeline);
        var open = stages.First(x => x.Type == PipelineStageType.Open);
        var won = stages.First(x => x.Type == PipelineStageType.Won);
        var lost = stages.First(x => x.Type == PipelineStageType.Lost);
        var client = s.Db.Add(new Contact { CompanyId = s.Company.Id, FirstName = "Client" });

        Deal DealOn(User owner, PipelineStage stage, decimal value, DateTime movedAt, DateTime? createdAt = null)
        {
            var d = s.Db.Add(new Deal
            {
                CompanyId = s.Company.Id, ContactId = client.Id, Title = "D", Value = value, OwnerId = owner.Id,
                PipelineId = pipeline.Id, StageId = stage.Id, CreatedAt = createdAt ?? At(1, 10),
            });
            s.Db.Add(new DealStageHistory { CompanyId = s.Company.Id, DealId = d.Id, ToStageId = stage.Id, ToStageName = stage.Name, ChangedAt = movedAt });
            return d;
        }

        DealOn(s.Farrukh, won, 1000, At(5, 12));
        DealOn(s.Farrukh, won, 500, At(10, 12));
        DealOn(s.Farrukh, lost, 900, At(11, 12));
        DealOn(s.Nigina, won, 4000, At(12, 12), createdAt: At(3, 10));
        DealOn(s.Nigina, won, 7000, At(10, 12).AddMonths(-1), createdAt: At(1, 10).AddMonths(-1)); // last month
        var reopened = DealOn(s.Nigina, won, 9000, At(9, 12));
        reopened.StageId = open.Id;                                          // reopened since: not a win
        // Imported win with no stage history: its last update (in November) counts.
        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = client.Id, Title = "Imported", Value = 200, OwnerId = s.Farrukh.Id,
            PipelineId = pipeline.Id, StageId = won.Id, CreatedAt = At(1, 10).AddMonths(-2), UpdatedAt = At(14, 10) });
        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = client.Id, Title = "Old import", Value = 999, OwnerId = s.Farrukh.Id,
            PipelineId = pipeline.Id, StageId = won.Id, CreatedAt = At(1, 10).AddMonths(-2), UpdatedAt = At(14, 10).AddMonths(-1) });
        s.Db.Context.SaveChanges();
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "t", AssignedTo = s.Farrukh.Id, Status = TaskItemStatus.Completed, UpdatedAt = At(6, 10) });
        s.Db.Add(new TaskItem { CompanyId = s.Company.Id, Title = "t", AssignedTo = s.Farrukh.Id, Status = TaskItemStatus.Todo, DueDate = At(2, 10) });
        var chat = s.Db.Add(new Conversation { CompanyId = s.Company.Id, ContactId = client.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = "acc", ExternalThreadId = "t1" });
        s.Db.Add(new Communication { CompanyId = s.Company.Id, ConversationId = chat.Id, ContactId = client.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Outbound, Content = "hi", SenderUserId = s.Nigina.Id, Timestamp = At(8, 10) });
        s.Db.Add(new Communication { CompanyId = s.Company.Id, ConversationId = chat.Id, ContactId = client.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Inbound, Content = "hey", Timestamp = At(8, 11) });
        await s.Start(s.Farrukh, At(16, 9, 30));
        s.Clock.Utc = At(16, 12, 30);

        var rating = await s.Rating.GetAsync(s.Company.Id, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30));

        var first = rating.Rows[0];
        Assert.Equal(s.Nigina.Id, first.UserId);
        Assert.Equal(1, first.Rank);
        Assert.Equal(1, first.WonCount);
        Assert.Equal(4000m, first.WonValue);
        Assert.Equal(1, first.MessagesSent);
        Assert.Equal(100, first.ConversionPercent);
        Assert.Equal(2, first.NewDeals); // the 4000 deal and the reopened one were created in November

        var second = rating.Rows.Single(r => r.UserId == s.Farrukh.Id);
        Assert.Equal(2, second.Rank);
        Assert.Equal(3, second.WonCount);
        Assert.Equal(1700m, second.WonValue);
        Assert.Equal(566.67m, second.AverageDeal);
        Assert.Equal(1, second.LostCount);
        Assert.Equal(75, second.ConversionPercent);
        Assert.Equal(1, second.TasksDone);
        Assert.Equal(1, second.TasksOverdue);
        Assert.Equal(180, second.WorkedMinutes);
        Assert.Equal(1, second.LateDays);

        Assert.Null(rating.Rows.Single(r => r.UserId == s.Owner.Id).ConversionPercent);
        Assert.Equal("TJS", rating.Currency);
    }
}
