using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BusinessOS.Infrastructure.Realtime;

// Chat hub. Group membership is derived from the connection's JWT claims (not ICurrentTenantContext - that is
// AsyncLocal, scoped to one HTTP request, and does not flow into a long-lived connection).
//
// Groups every connection joins on connect (see IRealtimeNotifier for why):
//   company:{id}:all | :owners | :admins | :branch:{branchId} | :user:{userId}
// plus, on request, company:{id}:conversation:{conversationId} for the chat the user has OPEN.
//
// Server -> client events (payloads in FRONTEND_HANDOFF.md): newCommunication (legacy), MessageCreated, MessageUpdated,
// MessageDeleted, ReactionChanged, MessagePinned, ConversationUpdated, UnreadCountsChanged, ContactProfileUpdated,
// Typing, ReadReceipt, PresenceChanged ({ userId, isOnline, lastSeenAt } for CRM users, to the whole company).
//
// Client -> server methods: JoinConversation(id), LeaveConversation(id), Typing(id), MarkRead(id, messageId?), and the call
// signaling set CallInvite / CallAccept / CallReject / CallBusy / CallEnd / SdpOffer / SdpAnswer / IceCandidate.
// Every method re-checks that the caller may see that conversation (same rules as the REST API - IConversationAccess);
// a conversation the caller cannot see answers exactly like one that does not exist.
[Authorize]
public class MessagingHub(IServiceScopeFactory scopeFactory, ICallService calls, IPresenceTracker presence) : Hub
{
    private const string JoinedKey = "joinedConversations";

    public override async Task OnConnectedAsync()
    {
        var identity = Identify();
        if (identity is null)
        {
            Context.Abort();
            return;
        }

        var (companyId, userId, role, branchId) = identity;
        var cameOnline = presence.Connected(companyId, userId, Context.ConnectionId);
        // Presence is company-wide for everyone. Chat traffic is not: agents (Sales/Support/Employee) stay out of
        // the "all"/"branch" groups and only get their own chats (user group) and the unassigned queue ("agents").
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupNames.Presence(companyId));
        await Groups.AddToGroupAsync(Context.ConnectionId, role.IsAgent() ? GroupNames.Agents(companyId) : GroupNames.All(companyId));
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupNames.User(companyId, userId));
        if (role == Role.Owner)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupNames.Owners(companyId));
        }

        if (role == Role.Admin)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupNames.Admins(companyId));
        }

        if (!string.IsNullOrEmpty(branchId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, role.IsAgent() ? GroupNames.AgentsBranch(companyId, branchId) : GroupNames.Branch(companyId, branchId));
        }

        if (cameOnline)
        {
            await Clients.Group(GroupNames.Presence(companyId)).SendAsync("PresenceChanged", new PresenceChangedEvent(userId, true, null));
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var identity = Identify();
        if (identity is not null)
        {
            var wentOffline = presence.Disconnected(identity.CompanyId, identity.UserId, Context.ConnectionId);
            if (wentOffline)
            {
                await AnnounceOfflineAsync(identity);
            }

            await calls.ConnectionLostAsync(identity.CompanyId, identity.UserId, Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    // Persists "last seen" and tells the company the user is offline. Best effort: never blocks the disconnect.
    private async Task AnnounceOfflineAsync(Identity identity)
    {
        var seenAt = DateTime.UtcNow;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IPresenceService>() is { } service)
            {
                seenAt = await service.MarkSeenAsync(identity.CompanyId, identity.UserId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // presence persistence must not break the disconnect
        }

        await Clients.Group(GroupNames.Presence(identity.CompanyId)).SendAsync("PresenceChanged", new PresenceChangedEvent(identity.UserId, false, seenAt));
    }

    // ------------------------------------------------------------------ internal calls (WebRTC signaling)
    // Events to the other side: CallInvite, CallAccept, CallReject, CallBusy, CallEnd, CallTimeout, CallAnsweredElsewhere,
    // SdpOffer, SdpAnswer, IceCandidate. See CallService for the lifecycle.

    // Returns { ok, callId, reason, timeoutSec }; reason = offline | busy | already_in_call | user_not_found | cannot_call_yourself.
    public Task<CallInviteResult> CallInvite(string toUserId, bool video = false) =>
        Identify() is { } id ? calls.InviteAsync(Actor(id), toUserId, video, Context.ConnectionAborted) : Task.FromResult(new CallInviteResult(false, null, "unauthorized", 0));

    public Task CallAccept(string callId) => With(id => calls.AcceptAsync(Actor(id), callId, Context.ConnectionAborted));

    public Task CallReject(string callId) => With(id => calls.RejectAsync(Actor(id), callId, busy: false, Context.ConnectionAborted));

    // Automatic "I am in another call" answer from the callee's client.
    public Task CallBusy(string callId) => With(id => calls.RejectAsync(Actor(id), callId, busy: true, Context.ConnectionAborted));

    public Task CallEnd(string callId) => With(id => calls.EndAsync(Actor(id), callId, Context.ConnectionAborted));

    public Task<bool> SdpOffer(string callId, string sdp) => Relay(callId, "SdpOffer", new { sdp });

    public Task<bool> SdpAnswer(string callId, string sdp) => Relay(callId, "SdpAnswer", new { sdp });

    // candidate = the RTCIceCandidateInit object ({ candidate, sdpMid, sdpMLineIndex, usernameFragment }).
    public Task<bool> IceCandidate(string callId, System.Text.Json.JsonElement candidate) => Relay(callId, "IceCandidate", candidate);

    private Task<bool> Relay(string callId, string name, object payload) =>
        Identify() is { } id ? calls.RelayAsync(Actor(id), callId, name, payload, Context.ConnectionAborted) : Task.FromResult(false);

    private Task With(Func<Identity, Task> action) => Identify() is { } id ? action(id) : Task.CompletedTask;

    private CallActor Actor(Identity id) => new(id.CompanyId, id.UserId, Context.ConnectionId);

    // The user opened a chat: from now on they receive Typing / ReadReceipt for it. Returns false when it does not exist
    // or is not visible to them.
    public async Task<bool> JoinConversation(string conversationId)
    {
        var identity = Identify();
        if (identity is null || !await CanAccessAsync(identity, conversationId))
        {
            return false;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupNames.Conversation(identity.CompanyId, conversationId));
        Joined().Add(conversationId);
        return true;
    }

    public async Task LeaveConversation(string conversationId)
    {
        var identity = Identify();
        if (identity is null)
        {
            return;
        }

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupNames.Conversation(identity.CompanyId, conversationId));
        Joined().Remove(conversationId);
    }

    // "<name> is typing..." for the others who have the chat open. Clients should send it at most every few seconds.
    // Only allowed for a conversation this connection joined (so it cannot be used to probe or spam other chats).
    public async Task Typing(string conversationId)
    {
        var identity = Identify();
        if (identity is null || !Joined().Contains(conversationId))
        {
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var name = await UserNameAsync(scope.ServiceProvider, identity);
        await Clients.GroupExcept(GroupNames.Conversation(identity.CompanyId, conversationId), Context.ConnectionId)
            .SendAsync("Typing", new { conversationId, userId = identity.UserId, userName = name, at = DateTime.UtcNow });
    }

    // Same as POST /conversations/{id}/read (messageId omitted = up to the newest message). Returns the new unread count,
    // or null when the conversation is not visible.
    public async Task<ConversationReadResultDto?> MarkRead(string conversationId, string? messageId = null)
    {
        var identity = Identify();
        if (identity is null || !await CanAccessAsync(identity, conversationId))
        {
            return null;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var conversations = scope.ServiceProvider.GetRequiredService<IConversationsService>();
        return await conversations.MarkReadAsync(identity.CompanyId, identity.UserId, conversationId, new MarkConversationReadRequest(messageId), cancellationToken: Context.ConnectionAborted);
    }

    private HashSet<string> Joined()
    {
        if (!Context.Items.TryGetValue(JoinedKey, out var existing) || existing is not HashSet<string> set)
        {
            set = [];
            Context.Items[JoinedKey] = set;
        }

        return set;
    }

    private async Task<bool> CanAccessAsync(Identity identity, string conversationId)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IConversationAccess>()
            .CanAccessAsync(identity.CompanyId, identity.Role, identity.BranchId, conversationId, Context.ConnectionAborted, identity.UserId);
    }

    private static async Task<string> UserNameAsync(IServiceProvider services, Identity identity)
    {
        var db = services.GetRequiredService<IAppDbContext>();
        var name = await db.Users.IgnoreQueryFilters().Where(u => u.Id == identity.UserId && u.CompanyId == identity.CompanyId).Select(u => u.Name).FirstOrDefaultAsync();
        return name ?? string.Empty;
    }

    private Identity? Identify()
    {
        var user = Context.User;
        var companyId = user?.FindFirst("companyId")?.Value;
        var userId = user?.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(companyId) || string.IsNullOrEmpty(userId) || !Enum.TryParse<Role>(user?.FindFirst("role")?.Value, out var role))
        {
            return null;
        }

        return new Identity(companyId, userId, role, user?.FindFirst("branchId")?.Value);
    }
}

internal record Identity(string CompanyId, string UserId, Role Role, string? BranchId);

internal static class GroupNames
{
    // Everyone except agents (they see only their own chats - RoleScopes).
    public static string All(string companyId) => $"company:{companyId}:all";
    public static string Presence(string companyId) => $"company:{companyId}:presence";
    public static string Agents(string companyId) => $"company:{companyId}:agents";
    public static string AgentsBranch(string companyId, string branchId) => $"company:{companyId}:agents:branch:{branchId}";
    public static string Owners(string companyId) => $"company:{companyId}:owners";
    public static string Admins(string companyId) => $"company:{companyId}:admins";
    public static string Branch(string companyId, string branchId) => $"company:{companyId}:branch:{branchId}";
    public static string User(string companyId, string userId) => $"company:{companyId}:user:{userId}";
    public static string Conversation(string companyId, string conversationId) => $"company:{companyId}:conversation:{conversationId}";
}
