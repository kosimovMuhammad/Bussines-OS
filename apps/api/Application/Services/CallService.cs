using System.Collections.Concurrent;
using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

// Who is calling from which SignalR connection.
public record CallActor(string CompanyId, string UserId, string ConnectionId);

public record CallInviteResult(bool Ok, string? CallId, string? Reason, int TimeoutSec);

// "Is this user connected right now?" - counts SignalR connections per user (updated by the hub).
public interface IPresenceTracker
{
    // True when this was the user's FIRST connection (they just came online).
    bool Connected(string companyId, string userId, string connectionId);
    // True when this was the user's LAST connection (they just went offline).
    bool Disconnected(string companyId, string userId, string connectionId);
    bool IsOnline(string companyId, string userId);
    IReadOnlySet<string> OnlineUserIds(string companyId);
}

public class PresenceTracker : IPresenceTracker
{
    private readonly ConcurrentDictionary<(string, string), ConcurrentDictionary<string, byte>> connections = new();
    private readonly object gate = new();

    public bool Connected(string companyId, string userId, string connectionId)
    {
        lock (gate)
        {
            var set = connections.GetOrAdd((companyId, userId), _ => new());
            var first = set.IsEmpty;
            set.TryAdd(connectionId, 0);
            return first;
        }
    }

    public bool Disconnected(string companyId, string userId, string connectionId)
    {
        lock (gate)
        {
            if (!connections.TryGetValue((companyId, userId), out var set) || !set.TryRemove(connectionId, out _))
            {
                return false;
            }

            if (!set.IsEmpty)
            {
                return false;
            }

            connections.TryRemove((companyId, userId), out _);
            return true;
        }
    }

    public IReadOnlySet<string> OnlineUserIds(string companyId) =>
        connections.Where(kv => kv.Key.Item1 == companyId && !kv.Value.IsEmpty).Select(kv => kv.Key.Item2).ToHashSet();

    public bool IsOnline(string companyId, string userId) => connections.TryGetValue((companyId, userId), out var set) && !set.IsEmpty;
}

public interface ICallService
{
    Task<CallInviteResult> InviteAsync(CallActor caller, string toUserId, bool video, CancellationToken cancellationToken = default);
    Task AcceptAsync(CallActor actor, string callId, CancellationToken cancellationToken = default);
    Task RejectAsync(CallActor actor, string callId, bool busy, CancellationToken cancellationToken = default);
    Task EndAsync(CallActor actor, string callId, CancellationToken cancellationToken = default);
    // name: SdpOffer | SdpAnswer | IceCandidate. Returns false when the caller is not part of that live call.
    Task<bool> RelayAsync(CallActor actor, string callId, string name, object payload, CancellationToken cancellationToken = default);
    Task ConnectionLostAsync(string companyId, string userId, string connectionId, CancellationToken cancellationToken = default);
}

// WebRTC signaling for calls between two CRM users. The browsers set up the media path (peer-to-peer, or through the
// TURN server from GET /calls/ice-servers); this service only relays SDP offers/answers and ICE candidates over the
// existing SignalR connection and keeps the call lifecycle + CallLog.
//
//   CallInvite(to, video) -> callee's tabs ring (event CallInvite) -> CallAccept | CallReject | CallBusy | CallTimeout (30 s)
//   after accept: SdpOffer / SdpAnswer / IceCandidate go to the OTHER side's connection; CallEnd from either side.
//
// Live-call state is in memory (one API instance, or sticky routing): a call only exists while both people are connected to
// that instance; CallLog in the database is the durable history. Authorization: both users must belong to the same
// company, the callee must be an active user, and every later message is checked against the call's two participants.
public class CallService(
    IServiceScopeFactory scopeFactory,
    IRealtimeNotifier notifier,
    IPresenceTracker presence,
    ILogger<CallService> logger,
    TimeSpan? ringTimeout = null) : ICallService
{
    public static readonly TimeSpan DefaultRingTimeout = TimeSpan.FromSeconds(30);

    private sealed class LiveCall
    {
        public required string Id { get; init; }
        public required string CompanyId { get; init; }
        public required string CallerUserId { get; init; }
        public required string CalleeUserId { get; init; }
        public required string CallerConnection { get; init; }
        public string? CalleeConnection { get; set; }
        public bool Video { get; init; }
        public CallStatus Status { get; set; } = CallStatus.Ringing;
        public DateTime? AnsweredAt { get; set; }
        public CancellationTokenSource Timer { get; } = new();
        public object Gate { get; } = new();
    }

    private readonly ConcurrentDictionary<string, LiveCall> live = new();
    private TimeSpan RingTimeout => ringTimeout ?? DefaultRingTimeout;

    public async Task<CallInviteResult> InviteAsync(CallActor caller, string toUserId, bool video, CancellationToken cancellationToken = default)
    {
        if (toUserId == caller.UserId)
        {
            return new CallInviteResult(false, null, "cannot_call_yourself", 0);
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var people = await db.Users.IgnoreQueryFilters()
            .Where(u => u.CompanyId == caller.CompanyId && (u.Id == toUserId || u.Id == caller.UserId))
            .Select(u => new { u.Id, u.Name, u.Status, u.AvatarUrl }).ToListAsync(cancellationToken);
        var callee = people.FirstOrDefault(p => p.Id == toUserId);
        var me = people.FirstOrDefault(p => p.Id == caller.UserId);
        if (callee is null || me is null || callee.Status != UserStatus.Active)
        {
            return new CallInviteResult(false, null, "user_not_found", 0);
        }

        if (InCall(caller.CompanyId, caller.UserId))
        {
            return new CallInviteResult(false, null, "already_in_call", 0);
        }

        var log = new CallLog { CompanyId = caller.CompanyId, CallerUserId = caller.UserId, CalleeUserId = toUserId, IsVideo = video };

        if (!presence.IsOnline(caller.CompanyId, toUserId))
        {
            log.Status = CallStatus.Missed;
            log.EndedAt = DateTime.UtcNow;
            log.EndReason = "offline";
            await SaveMissedAsync(db, scope.ServiceProvider, log, me.Name, me.AvatarUrl, cancellationToken);
            return new CallInviteResult(false, log.Id, "offline", 0);
        }

        if (InCall(caller.CompanyId, toUserId))
        {
            log.Status = CallStatus.Busy;
            log.EndedAt = DateTime.UtcNow;
            log.EndReason = "busy";
            await SaveMissedAsync(db, scope.ServiceProvider, log, me.Name, me.AvatarUrl, cancellationToken);
            await notifier.PublishToConnectionAsync(caller.ConnectionId, "CallBusy", new { callId = log.Id, userId = toUserId }, cancellationToken);
            return new CallInviteResult(false, log.Id, "busy", 0);
        }

        db.CallLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);

        var call = new LiveCall
        {
            Id = log.Id, CompanyId = caller.CompanyId, CallerUserId = caller.UserId, CalleeUserId = toUserId,
            CallerConnection = caller.ConnectionId, Video = video,
        };
        live[call.Id] = call;
        _ = Task.Run(() => RingTimeoutAsync(call));

        await notifier.PublishToUserAsync(caller.CompanyId, toUserId, "CallInvite",
            new { callId = call.Id, fromUserId = caller.UserId, fromName = me.Name, video, at = DateTime.UtcNow, timeoutSec = (int)RingTimeout.TotalSeconds }, cancellationToken);
        await Safely(() => scope.ServiceProvider.GetRequiredService<INotificationService>().NotifyIncomingCallAsync(
            caller.CompanyId, toUserId, call.Id, me.Name, me.AvatarUrl, video, cancellationToken));
        return new CallInviteResult(true, call.Id, null, (int)RingTimeout.TotalSeconds);
    }

    public async Task AcceptAsync(CallActor actor, string callId, CancellationToken cancellationToken = default)
    {
        if (!TryGet(actor, callId, out var call) || actor.UserId != call.CalleeUserId)
        {
            return;
        }

        lock (call.Gate)
        {
            if (call.Status != CallStatus.Ringing)
            {
                return;
            }

            call.Status = CallStatus.Accepted;
            call.CalleeConnection = actor.ConnectionId;
            call.AnsweredAt = DateTime.UtcNow;
            call.Timer.Cancel();
        }

        await UpdateLogAsync(call, log => { log.Status = CallStatus.Accepted; log.AnsweredAt = call.AnsweredAt; }, cancellationToken);
        await ResolveRingingAsync(call, cancellationToken);
        await notifier.PublishToConnectionAsync(call.CallerConnection, "CallAccept", new { callId, byUserId = actor.UserId }, cancellationToken);
        // The callee's OTHER tabs/devices stop ringing.
        await notifier.PublishToUserAsync(call.CompanyId, call.CalleeUserId, "CallAnsweredElsewhere", new { callId }, cancellationToken, excludeConnectionId: actor.ConnectionId);
    }

    public async Task RejectAsync(CallActor actor, string callId, bool busy, CancellationToken cancellationToken = default)
    {
        if (!TryGet(actor, callId, out var call) || actor.UserId != call.CalleeUserId)
        {
            return;
        }

        lock (call.Gate)
        {
            if (call.Status != CallStatus.Ringing)
            {
                return;
            }

            call.Status = busy ? CallStatus.Busy : CallStatus.Rejected;
            call.Timer.Cancel();
        }

        live.TryRemove(callId, out _);
        var status = busy ? CallStatus.Busy : CallStatus.Rejected;
        await UpdateLogAsync(call, log => { log.Status = status; log.EndedAt = DateTime.UtcNow; log.EndReason = busy ? "busy" : "rejected"; }, cancellationToken);
        await ResolveRingingAsync(call, cancellationToken);
        await notifier.PublishToConnectionAsync(call.CallerConnection, busy ? "CallBusy" : "CallReject", new { callId, userId = actor.UserId }, cancellationToken);
        await notifier.PublishToUserAsync(call.CompanyId, call.CalleeUserId, "CallAnsweredElsewhere", new { callId }, cancellationToken, excludeConnectionId: actor.ConnectionId);
    }

    public async Task EndAsync(CallActor actor, string callId, CancellationToken cancellationToken = default)
    {
        if (!TryGet(actor, callId, out var call))
        {
            return;
        }

        await FinishAsync(call, actor.UserId == call.CallerUserId ? "caller" : "callee", reason: null, cancellationToken);
    }

    public async Task<bool> RelayAsync(CallActor actor, string callId, string name, object payload, CancellationToken cancellationToken = default)
    {
        if (!TryGet(actor, callId, out var call) || name is not ("SdpOffer" or "SdpAnswer" or "IceCandidate"))
        {
            return false;
        }

        var body = new { callId, fromUserId = actor.UserId, data = payload };
        if (actor.UserId == call.CallerUserId)
        {
            // Before the callee answers we do not know which of their tabs will, so early offers/candidates go to all of them.
            if (call.CalleeConnection is { } connection)
            {
                await notifier.PublishToConnectionAsync(connection, name, body, cancellationToken);
            }
            else
            {
                await notifier.PublishToUserAsync(call.CompanyId, call.CalleeUserId, name, body, cancellationToken);
            }
        }
        else
        {
            await notifier.PublishToConnectionAsync(call.CallerConnection, name, body, cancellationToken);
        }

        return true;
    }

    // A browser tab closed / lost its connection in the middle of a call.
    public async Task ConnectionLostAsync(string companyId, string userId, string connectionId, CancellationToken cancellationToken = default)
    {
        foreach (var call in live.Values.Where(c => c.CompanyId == companyId && (c.CallerConnection == connectionId || c.CalleeConnection == connectionId)).ToList())
        {
            await FinishAsync(call, call.CallerConnection == connectionId ? "caller" : "callee", reason: "disconnected", cancellationToken);
        }
    }

    // ------------------------------------------------------------------ lifecycle

    private async Task RingTimeoutAsync(LiveCall call)
    {
        try
        {
            await Task.Delay(RingTimeout, call.Timer.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await FinishAsync(call, "system", reason: "timeout", CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Call timeout handling failed for {CallId}", call.Id);
        }
    }

    // Ends a call whatever state it is in: ringing -> Missed (cancelled by the caller / timeout), accepted -> Ended with duration.
    private async Task FinishAsync(LiveCall call, string by, string? reason, CancellationToken cancellationToken)
    {
        CallStatus finalStatus;
        string endReason;
        int? duration = null;
        lock (call.Gate)
        {
            if (call.Status is CallStatus.Ended or CallStatus.Missed or CallStatus.Rejected or CallStatus.Busy)
            {
                return;
            }

            call.Timer.Cancel();
            if (call.Status == CallStatus.Accepted)
            {
                finalStatus = CallStatus.Ended;
                endReason = reason ?? "hangup";
                duration = (int)Math.Max(0, (DateTime.UtcNow - (call.AnsweredAt ?? DateTime.UtcNow)).TotalSeconds);
            }
            else
            {
                finalStatus = CallStatus.Missed;
                endReason = reason ?? "cancelled";
            }

            call.Status = finalStatus;
        }

        live.TryRemove(call.Id, out _);
        var ended = DateTime.UtcNow;
        await UpdateLogAsync(call, log => { log.Status = finalStatus; log.EndedAt = ended; log.DurationSec = duration; log.EndReason = endReason; }, cancellationToken);

        if (finalStatus == CallStatus.Ended)
        {
            var payload = new { callId = call.Id, reason = endReason, durationSec = duration, by };
            await Safely(() => notifier.PublishToConnectionAsync(call.CallerConnection, "CallEnd", payload, cancellationToken));
            if (call.CalleeConnection is { } connection)
            {
                await Safely(() => notifier.PublishToConnectionAsync(connection, "CallEnd", payload, cancellationToken));
            }
        }
        else
        {
            // Never answered. Timeout tells both sides; a caller who hung up while it rang just stops the ringing.
            var name = endReason == "timeout" ? "CallTimeout" : "CallEnd";
            var payload = new { callId = call.Id, reason = endReason, by };
            await Safely(() => notifier.PublishToConnectionAsync(call.CallerConnection, name, payload, cancellationToken));
            await Safely(() => notifier.PublishToUserAsync(call.CompanyId, call.CalleeUserId, name, payload, cancellationToken));
            await NotifyMissedAsync(call.CompanyId, call.CallerUserId, call.CalleeUserId, call.Id, call.Video, cancellationToken);
        }
    }

    private async Task UpdateLogAsync(LiveCall call, Action<CallLog> change, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var log = await db.CallLogs.IgnoreQueryFilters().FirstOrDefaultAsync(l => l.Id == call.Id && l.CompanyId == call.CompanyId, cancellationToken);
            if (log is not null)
            {
                change(log);
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not update the call log {CallId}", call.Id);
        }
    }

    private async Task SaveMissedAsync(IAppDbContext db, IServiceProvider services, CallLog log, string callerName, string? callerAvatarUrl, CancellationToken cancellationToken)
    {
        db.CallLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        await services.GetRequiredService<INotificationService>().NotifyMissedCallAsync(
            log.CompanyId, log.CalleeUserId, log.Id, callerName, callerAvatarUrl, log.IsVideo, cancellationToken);
    }

    // Answered or declined: the callee's "Incoming call" notification is done (best effort).
    private async Task ResolveRingingAsync(LiveCall call, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<INotificationService>().ResolveCallAsync(call.CompanyId, call.CalleeUserId, call.Id, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Resolving the incoming-call notification failed for {CallId}", call.Id);
        }
    }

    private async Task NotifyMissedAsync(string companyId, string callerId, string calleeId, string callId, bool video, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
            var caller = await db.Users.IgnoreQueryFilters().Where(u => u.Id == callerId && u.CompanyId == companyId).Select(u => new { u.Name, u.AvatarUrl }).FirstOrDefaultAsync(cancellationToken);
            await scope.ServiceProvider.GetRequiredService<INotificationService>().NotifyMissedCallAsync(
                companyId, calleeId, callId, caller?.Name ?? "A colleague", caller?.AvatarUrl, video, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Missed-call notification failed for {CallId}", callId);
        }
    }

    private async Task Safely(Func<Task> publish)
    {
        try
        {
            await publish();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Call event publish failed");
        }
    }

    private bool TryGet(CallActor actor, string callId, out LiveCall call)
    {
        // Same company + one of the two participants, otherwise it is as if the call did not exist.
        if (live.TryGetValue(callId, out var found) && found.CompanyId == actor.CompanyId && (found.CallerUserId == actor.UserId || found.CalleeUserId == actor.UserId))
        {
            call = found;
            return true;
        }

        call = null!;
        return false;
    }

    private bool InCall(string companyId, string userId) =>
        live.Values.Any(c => c.CompanyId == companyId && (c.CallerUserId == userId || c.CalleeUserId == userId));
}
