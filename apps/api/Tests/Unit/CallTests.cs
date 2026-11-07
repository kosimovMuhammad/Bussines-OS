using System.Security.Cryptography;
using System.Text;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Part I: internal calls - lifecycle, signaling relay, call log, missed-call notifications, ICE credentials.
public class CallTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Ann { get; }
        public User Bob { get; }
        public User Cid { get; }
        public FakeRealtimeNotifier Notifier { get; } = new();
        public PresenceTracker Presence { get; } = new();
        public CallService Calls { get; }

        public Fixture(TimeSpan? ring = null)
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Ann = Db.Add(new User { CompanyId = Company.Id, Name = "Ann", Email = "a@x.test", Role = Role.Sales });
            Bob = Db.Add(new User { CompanyId = Company.Id, Name = "Bob", Email = "b@x.test", Role = Role.Sales });
            Cid = Db.Add(new User { CompanyId = Company.Id, Name = "Cid", Email = "c@x.test", Role = Role.Sales });
            var services = new ServiceCollection();
            services.AddSingleton<BusinessOS.Application.Abstraction.IAppDbContext>(Db.Context);
            services.AddScoped<INotificationService>(_ => new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance));
            Calls = new CallService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), Notifier, Presence, NullLogger<CallService>.Instance, ring ?? TimeSpan.FromSeconds(30));
            foreach (var (user, connection) in new[] { (Ann, "ann-1"), (Bob, "bob-1"), (Bob, "bob-2"), (Cid, "cid-1") })
            {
                Presence.Connected(Company.Id, user.Id, connection);
            }
        }

        public CallActor As(User user, string connection) => new(Company.Id, user.Id, connection);

        public CallLog Log(string id) { Db.Context.ChangeTracker.Clear(); return Db.Context.CallLogs.Single(c => c.Id == id); }

        public bool Sent(string connection, string name) => Notifier.ConnectionEvents.Any(e => e.ConnectionId == connection && e.Name == name);

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Invite_RingsTheCalleesTabs_AcceptStopsTheOthers_OfferAnswerCandidatesGoToTheRightConnections_HangupLogsDuration()
    {
        using var f = new Fixture();

        var invite = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, video: true);

        Assert.True(invite.Ok);
        var ring = Assert.Single(f.Notifier.UserEvents, e => e.Name == "CallInvite");
        Assert.Equal(f.Bob.Id, ring.UserId);
        Assert.Equal(CallStatus.Ringing, f.Log(invite.CallId!).Status);

        // An offer sent before anyone answered reaches all of Bob's tabs (the user group)...
        Assert.True(await f.Calls.RelayAsync(f.As(f.Ann, "ann-1"), invite.CallId!, "SdpOffer", new { sdp = "early" }));
        Assert.Contains(f.Notifier.UserEvents, e => e.Name == "SdpOffer");

        await f.Calls.AcceptAsync(f.As(f.Bob, "bob-2"), invite.CallId!);

        Assert.True(f.Sent("ann-1", "CallAccept"));
        var elsewhere = Assert.Single(f.Notifier.UserEventsEx, e => e.Name == "CallAnsweredElsewhere");
        Assert.Equal("bob-2", elsewhere.Exclude);   // Bob's other tab stops ringing, the answering one does not get the event
        Assert.Equal(CallStatus.Accepted, f.Log(invite.CallId!).Status);

        // ...afterwards signaling is point-to-point.
        Assert.True(await f.Calls.RelayAsync(f.As(f.Ann, "ann-1"), invite.CallId!, "SdpOffer", new { sdp = "o" }));
        Assert.True(await f.Calls.RelayAsync(f.As(f.Bob, "bob-2"), invite.CallId!, "SdpAnswer", new { sdp = "a" }));
        Assert.True(await f.Calls.RelayAsync(f.As(f.Bob, "bob-2"), invite.CallId!, "IceCandidate", new { candidate = "c" }));
        Assert.True(f.Sent("bob-2", "SdpOffer"));
        Assert.False(f.Sent("bob-1", "SdpOffer"));
        Assert.True(f.Sent("ann-1", "SdpAnswer"));
        Assert.True(f.Sent("ann-1", "IceCandidate"));

        await Task.Delay(1100);
        await f.Calls.EndAsync(f.As(f.Bob, "bob-2"), invite.CallId!);

        var log = f.Log(invite.CallId!);
        Assert.Equal((CallStatus.Ended, "hangup", true), (log.Status, log.EndReason, log.IsVideo));
        Assert.InRange(log.DurationSec!.Value, 1, 5);
        Assert.True(f.Sent("ann-1", "CallEnd") && f.Sent("bob-2", "CallEnd"));
        var ringing = Assert.Single(f.Db.Context.Notifications);      // the "incoming call" note is resolved, never turned into "missed"
        Assert.Equal((NotificationType.IncomingCall, true), (ringing.Type, ringing.IsRead));
    }

    [Fact]
    public async Task Reject_NotifiesTheCaller_AndBusyCallsAreRefusedAutomatically()
    {
        using var f = new Fixture();
        var first = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);

        await f.Calls.RejectAsync(f.As(f.Bob, "bob-1"), first.CallId!, busy: false);
        Assert.True(f.Sent("ann-1", "CallReject"));
        Assert.Equal((CallStatus.Rejected, "rejected"), (f.Log(first.CallId!).Status, f.Log(first.CallId!).EndReason));

        // Bob is now talking to Cid; Ann calls him again -> busy, logged, caller told, Bob gets a "missed call" note.
        var cidCall = await f.Calls.InviteAsync(f.As(f.Cid, "cid-1"), f.Bob.Id, false);
        await f.Calls.AcceptAsync(f.As(f.Bob, "bob-1"), cidCall.CallId!);
        var busy = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);

        Assert.Equal((false, "busy"), (busy.Ok, busy.Reason));
        Assert.True(f.Sent("ann-1", "CallBusy"));
        Assert.Equal(CallStatus.Busy, f.Log(busy.CallId!).Status);
        var note = Assert.Single(f.Db.Context.Notifications, n => n.Type == NotificationType.MissedCall);   // (plus the resolved "incoming" rows of the earlier calls)
        Assert.Equal((f.Bob.Id, NotificationType.MissedCall), (note.UserId, note.Type));

        // The callee's client can also answer "busy" itself.
        var second = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Cid.Id, false);   // Cid is in a call with Bob -> busy as well
        Assert.Equal("busy", second.Reason);
    }

    [Fact]
    public async Task NoAnswer_TimesOut_AsMissed_AndTheCalleeIsNotified_CallerHangupWhileRingingIsMissedToo()
    {
        using var f = new Fixture(TimeSpan.FromMilliseconds(150));

        var call = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);
        await Task.Delay(700);

        var log = f.Log(call.CallId!);
        Assert.Equal((CallStatus.Missed, "timeout"), (log.Status, log.EndReason));
        Assert.True(f.Sent("ann-1", "CallTimeout"));
        Assert.Contains(f.Notifier.UserEvents, e => e.Name == "CallTimeout" && e.UserId == f.Bob.Id);
        var note = Assert.Single(f.Db.Context.Notifications);
        Assert.Equal(("Ann", "Missed call", f.Bob.Id, NotificationType.MissedCall), (note.Title, note.Body, note.UserId, note.Type));

        using var g = new Fixture();
        var cancelled = await g.Calls.InviteAsync(g.As(g.Ann, "ann-1"), g.Bob.Id, false);
        await g.Calls.EndAsync(g.As(g.Ann, "ann-1"), cancelled.CallId!);
        Assert.Equal((CallStatus.Missed, "cancelled"), (g.Log(cancelled.CallId!).Status, g.Log(cancelled.CallId!).EndReason));
        Assert.Single(g.Db.Context.Notifications);
        // a call that ended cannot be answered any more
        await g.Calls.AcceptAsync(g.As(g.Bob, "bob-1"), cancelled.CallId!);
        Assert.False(g.Sent("ann-1", "CallAccept"));
    }

    [Fact]
    public async Task OfflineCallee_IsLoggedAsMissed_Immediately_WithANotification()
    {
        using var f = new Fixture();
        f.Presence.Disconnected(f.Company.Id, f.Bob.Id, "bob-1");
        f.Presence.Disconnected(f.Company.Id, f.Bob.Id, "bob-2");

        var result = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);

        Assert.Equal((false, "offline"), (result.Ok, result.Reason));
        Assert.Equal((CallStatus.Missed, "offline"), (f.Log(result.CallId!).Status, f.Log(result.CallId!).EndReason));
        Assert.Single(f.Db.Context.Notifications);
        Assert.DoesNotContain(f.Notifier.UserEvents, e => e.Name == "CallInvite");
    }

    [Fact]
    public async Task Guards_NoSelfCalls_NoCrossCompany_NoOutsidersInSignaling_NoDoubleCalls()
    {
        using var f = new Fixture();
        var other = f.Db.Add(new Company { Name = "Other" });
        var stranger = f.Db.Add(new User { CompanyId = other.Id, Name = "Eve", Email = "e@x.test" });
        f.Presence.Connected(other.Id, stranger.Id, "eve-1");

        Assert.Equal("cannot_call_yourself", (await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Ann.Id, false)).Reason);
        Assert.Equal("user_not_found", (await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), stranger.Id, false)).Reason);
        Assert.Equal("user_not_found", (await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), "missing", false)).Reason);

        var call = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);
        Assert.Equal("already_in_call", (await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Cid.Id, false)).Reason);
        // Cid is not part of the call, Eve is in another company: both are ignored and never receive anything.
        Assert.False(await f.Calls.RelayAsync(f.As(f.Cid, "cid-1"), call.CallId!, "SdpOffer", new { sdp = "x" }));
        Assert.False(await f.Calls.RelayAsync(new CallActor(other.Id, stranger.Id, "eve-1"), call.CallId!, "SdpOffer", new { sdp = "x" }));
        Assert.False(await f.Calls.RelayAsync(f.As(f.Ann, "ann-1"), call.CallId!, "Evil", new { }));
        await f.Calls.AcceptAsync(f.As(f.Cid, "cid-1"), call.CallId!);   // only the callee can answer
        await f.Calls.EndAsync(f.As(f.Cid, "cid-1"), call.CallId!);      // only participants can end it
        Assert.Equal(CallStatus.Ringing, f.Log(call.CallId!).Status);

    }

    [Fact]
    public async Task ConnectionLostMidCall_EndsItWithReasonDisconnected()
    {
        using var f = new Fixture();
        var call = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);
        await f.Calls.AcceptAsync(f.As(f.Bob, "bob-1"), call.CallId!);

        await f.Calls.ConnectionLostAsync(f.Company.Id, f.Bob.Id, "bob-1");

        Assert.Equal((CallStatus.Ended, "disconnected"), (f.Log(call.CallId!).Status, f.Log(call.CallId!).EndReason));
        Assert.True(f.Sent("ann-1", "CallEnd"));
        // Bob's other tab closing later changes nothing (the call is already over).
        await f.Calls.ConnectionLostAsync(f.Company.Id, f.Bob.Id, "bob-2");
    }

    [Fact]
    public async Task History_ShowsMyCallsWithOutcomeFromMyPointOfView_NewestFirst_AndPages()
    {
        using var f = new Fixture();
        var answered = await f.Calls.InviteAsync(f.As(f.Ann, "ann-1"), f.Bob.Id, false);
        await f.Calls.AcceptAsync(f.As(f.Bob, "bob-1"), answered.CallId!);
        await f.Calls.EndAsync(f.As(f.Ann, "ann-1"), answered.CallId!);
        await Task.Delay(5);
        var missed = await f.Calls.InviteAsync(f.As(f.Cid, "cid-1"), f.Ann.Id, true);
        await f.Calls.EndAsync(f.As(f.Cid, "cid-1"), missed.CallId!);
        var history = new CallHistoryService(f.Db.Context, new ConfigurationBuilder().Build());

        var mine = await history.ListAsync(f.Company.Id, f.Ann.Id, null, null, 50);
        var withBob = await history.ListAsync(f.Company.Id, f.Ann.Id, f.Bob.Id, null, 50);
        var bobs = await history.ListAsync(f.Company.Id, f.Bob.Id, null, null, 50);
        var page1 = await history.ListAsync(f.Company.Id, f.Ann.Id, null, null, 1);
        var page2 = await history.ListAsync(f.Company.Id, f.Ann.Id, null, page1.NextBefore, 1);

        Assert.Equal([("Incoming", "Missed", "Cid", true), ("Outgoing", "Answered", "Bob", false)], mine.Items.Select(c => (c.Direction, c.Outcome, c.OtherUserName, c.Video)));
        Assert.Single(withBob.Items);
        Assert.Equal("Incoming", Assert.Single(bobs.Items).Direction);
        Assert.True(page1.HasMore);
        Assert.Equal(answered.CallId, Assert.Single(page2.Items).Id);
    }

    [Fact]
    public async Task History_AllCompany_ListsCallsOfOthersToo_ButDefaultStaysParticipantOnly()
    {
        using var f = new Fixture();
        var call = await f.Calls.InviteAsync(f.As(f.Bob, "bob-1"), f.Cid.Id, false);
        await f.Calls.EndAsync(f.As(f.Bob, "bob-1"), call.CallId!);
        var history = new CallHistoryService(f.Db.Context, new ConfigurationBuilder().Build());

        var annOwn = await history.ListAsync(f.Company.Id, f.Ann.Id, null, null, 50);
        var annAll = await history.ListAsync(f.Company.Id, f.Ann.Id, null, null, 50, default, allCompany: true);

        Assert.Empty(annOwn.Items);
        var row = Assert.Single(annAll.Items);
        Assert.Equal((f.Bob.Id, f.Cid.Id), (row.CallerUserId, row.CalleeUserId));
        Assert.Equal(("Outgoing", "Cid"), (row.Direction, row.OtherUserName));
    }

    // The permission filter fails closed on an action without [RequireModule]; this once locked every role out of /calls.
    [Fact]
    public void CallsController_DeclaresItsModule_SoThePermissionFilterDoesNotDenyEveryone()
    {
        var module = typeof(BusinessOS.WebApi.Controllers.CallsController)
            .GetCustomAttributes(typeof(BusinessOS.WebApi.Authorization.RequireModuleAttribute), true);
        Assert.NotEmpty(module);
    }

    [Fact]
    public void IceServers_StunOnlyWithoutASecret_ElseTimeLimitedTurnCredentialsPerCoturnRestAuth()
    {
        var plain = new CallHistoryService(null!, new ConfigurationBuilder().Build()).GetIceServers("u1");
        Assert.Single(plain.IceServers);
        Assert.Null(plain.IceServers[0].Credential);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["STUN_URLS"] = "stun:turn.example.com:3478", ["TURN_URLS"] = "turn:turn.example.com:3478?transport=udp, turns:turn.example.com:5349?transport=tcp", ["TURN_SECRET"] = "s3cret",
        }).Build();
        var result = new CallHistoryService(null!, config).GetIceServers("user-7");

        Assert.Equal(2, result.IceServers.Count);
        Assert.Equal(["stun:turn.example.com:3478"], result.IceServers[0].Urls);
        var turn = result.IceServers[1];
        Assert.Equal(2, turn.Urls.Count);
        var (expiry, user) = (turn.Username!.Split(':')[0], turn.Username.Split(':')[1]);
        Assert.Equal("user-7", user);
        Assert.InRange(long.Parse(expiry) - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 3500, 3600);
        Assert.Equal(Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes("s3cret"), Encoding.UTF8.GetBytes(turn.Username))), turn.Credential);
        Assert.Equal(3600, result.TtlSeconds);
    }
}
