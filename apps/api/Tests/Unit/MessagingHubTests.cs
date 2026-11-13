using System.Security.Claims;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Realtime;
using BusinessOS.Tests.TestSupport;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace BusinessOS.Tests.Unit;

// H1: the hub's client methods - group membership on connect, JoinConversation / LeaveConversation / Typing / MarkRead -
// with the same visibility rules as REST. The hub is driven directly with small fakes for the SignalR plumbing.
public class MessagingHubTests
{
    private sealed class NoCalls : ICallService
    {
        public Task<CallInviteResult> InviteAsync(CallActor caller, string toUserId, bool video, CancellationToken cancellationToken = default) => Task.FromResult(new CallInviteResult(false, null, "n/a", 0));
        public Task AcceptAsync(CallActor actor, string callId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RejectAsync(CallActor actor, string callId, bool busy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EndAsync(CallActor actor, string callId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RelayAsync(CallActor actor, string callId, string name, object payload, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task ConnectionLostAsync(string companyId, string userId, string connectionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeContext(string connectionId, ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public bool Aborted { get; private set; }
        public override void Abort() => Aborted = true;
    }

    private sealed class FakeGroups : IGroupManager
    {
        public HashSet<(string Connection, string Group)> Members { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Members.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Members.Remove((connectionId, groupName));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeClientProxy(string target, List<(string Target, string Method, object? Arg)> log) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            log.Add((target, method, args.FirstOrDefault()));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeClients : IHubCallerClients
    {
        public List<(string Target, string Method, object? Arg)> Sent { get; } = [];
        public IClientProxy Group(string groupName) => new FakeClientProxy("group:" + groupName, Sent);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new FakeClientProxy($"group:{groupName}!{string.Join(',', excludedConnectionIds)}", Sent);
        public IClientProxy Caller => new FakeClientProxy("caller", Sent);
        public IClientProxy Others => new FakeClientProxy("others", Sent);
        public IClientProxy OthersInGroup(string groupName) => new FakeClientProxy("othersInGroup:" + groupName, Sent);
        public IClientProxy All => new FakeClientProxy("all", Sent);
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new FakeClientProxy("allExcept", Sent);
        public IClientProxy Client(string connectionId) => new FakeClientProxy("client:" + connectionId, Sent);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new FakeClientProxy("clients", Sent);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new FakeClientProxy("groups", Sent);
        public IClientProxy User(string userId) => new FakeClientProxy("user:" + userId, Sent);
        public IClientProxy Users(IReadOnlyList<string> userIds) => new FakeClientProxy("users", Sent);
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Olga { get; }
        public User Sam { get; }
        public Branch North { get; }
        public Contact Visible { get; }
        public Contact OtherBranch { get; }
        public FakeGroups Groups { get; } = new();
        public FakeClients Clients { get; } = new();
        public FakeRealtimeNotifier Notifier { get; } = new();
        public PresenceTracker Presence { get; } = new();
        public IServiceProvider Services { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            North = Db.Add(new Branch { CompanyId = Company.Id, Name = "North" });
            var south = Db.Add(new Branch { CompanyId = Company.Id, Name = "South" });
            Olga = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
            Sam = Db.Add(new User { CompanyId = Company.Id, Name = "Sam", Email = "s@x.test", Role = Role.Sales, BranchId = North.Id });
            Visible = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Mine", BranchId = North.Id });
            OtherBranch = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Theirs", BranchId = south.Id });

            var services = new ServiceCollection();
            services.AddSingleton<BusinessOS.Application.Abstraction.IAppDbContext>(Db.Context);
            services.AddScoped<IConversationAccess, ConversationAccess>();
            services.AddScoped<IPresenceService>(_ => new PresenceService(Db.Context, Presence));
            services.AddScoped<IConversationsService>(_ => new ConversationsService(Db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector(), Notifier));
            Services = services.BuildServiceProvider();
        }

        public MessagingHub Hub(User user, string connectionId = "conn-1", string? branch = null)
        {
            var claims = new List<Claim> { new("companyId", Company.Id), new("sub", user.Id), new("role", user.Role.ToString()) };
            if (branch is not null) claims.Add(new Claim("branchId", branch));
            var context = new FakeContext(connectionId, new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
            return new MessagingHub(Services.GetRequiredService<IServiceScopeFactory>(), new NoCalls(), Presence) { Context = context, Groups = Groups, Clients = Clients };
        }

        public Conversation Conv(Contact? contact, string thread = "t")
        {
            var c = Db.Add(new Conversation { CompanyId = Company.Id, ContactId = contact?.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = thread });
            Db.Context.Communications.Add(new Communication
            {
                CompanyId = Company.Id, ContactId = contact?.Id, ConversationId = c.Id, Channel = CommunicationChannel.Telegram, Direction = CommunicationDirection.Inbound,
                Content = "hello", ProviderMessageId = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow,
            });
            Db.Context.SaveChanges();
            return c;
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task OnConnected_JoinsCompanyUserRoleAndBranchGroups_AndAbortsWithoutClaims()
    {
        using var f = new Fixture();
        var owner = f.Hub(f.Olga);
        var sales = f.Hub(f.Sam, "conn-2", f.North.Id);

        await owner.OnConnectedAsync();
        await sales.OnConnectedAsync();

        Assert.Contains(("conn-1", $"company:{f.Company.Id}:all"), f.Groups.Members);
        Assert.Contains(("conn-1", $"company:{f.Company.Id}:owners"), f.Groups.Members);
        Assert.Contains(("conn-1", $"company:{f.Company.Id}:user:{f.Olga.Id}"), f.Groups.Members);
        Assert.Contains(("conn-1", $"company:{f.Company.Id}:presence"), f.Groups.Members);
        Assert.DoesNotContain(("conn-2", $"company:{f.Company.Id}:owners"), f.Groups.Members);

        // Sales is an agent (RoleScopes): presence + own user group + the unassigned-queue groups, never the
        // all/branch chat groups that would leak colleagues' chats.
        Assert.Contains(("conn-2", $"company:{f.Company.Id}:presence"), f.Groups.Members);
        Assert.Contains(("conn-2", $"company:{f.Company.Id}:agents"), f.Groups.Members);
        Assert.Contains(("conn-2", $"company:{f.Company.Id}:agents:branch:{f.North.Id}"), f.Groups.Members);
        Assert.DoesNotContain(("conn-2", $"company:{f.Company.Id}:all"), f.Groups.Members);
        Assert.DoesNotContain(("conn-2", $"company:{f.Company.Id}:branch:{f.North.Id}"), f.Groups.Members);

        var anonymous = new MessagingHub(f.Services.GetRequiredService<IServiceScopeFactory>(), new NoCalls(), new PresenceTracker()) { Context = new FakeContext("c", new ClaimsPrincipal(new ClaimsIdentity())), Groups = f.Groups, Clients = f.Clients };
        await anonymous.OnConnectedAsync();
        Assert.True(((FakeContext)anonymous.Context).Aborted);
    }

    [Fact]
    public async Task JoinConversation_FollowsTheRestVisibilityRules()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        var mine = f.Conv(f.Visible, "1");
        var theirs = f.Conv(f.OtherBranch, "2");
        var unlinked = f.Conv(null, "3");
        var sales = f.Hub(f.Sam, "conn-2", f.North.Id);
        var owner = f.Hub(f.Olga);

        Assert.True(await sales.JoinConversation(mine.Id));
        Assert.False(await sales.JoinConversation(theirs.Id));      // other branch
        Assert.False(await sales.JoinConversation(unlinked.Id));    // unlinked = Owner/Admin only
        Assert.False(await sales.JoinConversation("missing"));
        Assert.True(await owner.JoinConversation(unlinked.Id));
        Assert.True(await owner.JoinConversation(theirs.Id));

        Assert.Contains(("conn-2", $"company:{f.Company.Id}:conversation:{mine.Id}"), f.Groups.Members);
        Assert.DoesNotContain(("conn-2", $"company:{f.Company.Id}:conversation:{theirs.Id}"), f.Groups.Members);

        await sales.LeaveConversation(mine.Id);
        Assert.DoesNotContain(("conn-2", $"company:{f.Company.Id}:conversation:{mine.Id}"), f.Groups.Members);
    }

    [Fact]
    public async Task Typing_GoesToOthersInTheOpenChat_OnlyFromAConnectionThatJoinedIt()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        var chat = f.Conv(f.Visible, "1");
        var sales = f.Hub(f.Sam, "conn-2", f.North.Id);

        await sales.Typing(chat.Id);                    // not joined -> ignored
        Assert.Empty(f.Clients.Sent);

        await sales.JoinConversation(chat.Id);
        await sales.Typing(chat.Id);

        var sent = Assert.Single(f.Clients.Sent);
        Assert.Equal(($"group:company:{f.Company.Id}:conversation:{chat.Id}!conn-2", "Typing"), (sent.Target, sent.Method));
        var payload = sent.Arg!;
        Assert.Equal("Sam", payload.GetType().GetProperty("userName")!.GetValue(payload));
        Assert.Equal(f.Sam.Id, payload.GetType().GetProperty("userId")!.GetValue(payload));
    }

    [Fact]
    public async Task MarkRead_ReturnsTheNewUnreadCount_AndPublishesReadReceiptAndThePersonalCounter()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        var chat = f.Conv(f.Visible, "1");
        var theirs = f.Conv(f.OtherBranch, "2");
        var sales = f.Hub(f.Sam, "conn-2", f.North.Id);

        var result = await sales.MarkRead(chat.Id);
        var denied = await sales.MarkRead(theirs.Id);

        Assert.NotNull(result);
        Assert.Equal((chat.Id, 0), (result.ConversationId, result.UnreadCount));
        Assert.NotNull(result.LastReadMessageId);
        Assert.Null(denied);
        var receipt = Assert.Single(f.Notifier.ConversationEvents);
        Assert.Equal((f.Company.Id, chat.Id, "ReadReceipt"), (receipt.CompanyId, receipt.ConversationId, receipt.Name));
        var counter = Assert.Single(f.Notifier.UserEvents);
        Assert.Equal((f.Sam.Id, "UnreadCountsChanged"), (counter.UserId, counter.Name));
    }

    [Fact]
    public async Task ConversationAccess_MatchesTheDataContextFilter_ForEveryRole()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        var unbranched = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Anyone" });
        var open = f.Conv(unbranched, "open");
        var north = f.Conv(f.Visible, "north");
        var south = f.Conv(f.OtherBranch, "south");
        var unlinked = f.Conv(null, "unlinked");
        var access = new ConversationAccess(f.Db.Context);

        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Sales, f.North.Id, open.Id));
        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Sales, f.North.Id, north.Id));
        Assert.False(await access.CanAccessAsync(f.Company.Id, Role.Sales, f.North.Id, south.Id));
        Assert.False(await access.CanAccessAsync(f.Company.Id, Role.Manager, f.North.Id, unlinked.Id));
        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Admin, null, unlinked.Id));
        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Owner, null, south.Id));
        Assert.False(await access.CanAccessAsync("another-company", Role.Owner, null, north.Id));
    }

    [Fact]
    public async Task MarkReadOverRest_AlsoPublishesTheReceipt_AndOpenedConversationEventsCarryTheUpdateDto()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null);
        var chat = f.Conv(f.Visible, "1");
        var service = new ConversationsService(f.Db.Context, new FakeFileStorageService(), new SqliteUniqueViolationDetector(), f.Notifier,
            new ChatEventPublisher(f.Db.Context, new FakeFileStorageService(), f.Notifier, Microsoft.Extensions.Logging.Abstractions.NullLogger<ChatEventPublisher>.Instance));

        await service.MarkReadAsync(f.Company.Id, f.Olga.Id, chat.Id, new MarkConversationReadRequest());
        await service.UpdateAsync(f.Company.Id, f.Olga.Id, chat.Id, new UpdateConversationRequest(IsArchived: true));

        Assert.Single(f.Notifier.ConversationEvents, e => e.Name == "ReadReceipt");
        var update = f.Notifier.Events.Single(e => e.Name == "ConversationUpdated");
        Assert.True(Assert.IsType<ConversationUpdateDto>(update.Payload).IsArchived);
    }

    [Fact]
    public async Task Presence_FirstConnectionAnnouncesOnline_LastDisconnectPersistsLastSeenAndAnnouncesOffline()
    {
        using var f = new Fixture();
        var tab1 = f.Hub(f.Olga, "tab-1");
        var tab2 = f.Hub(f.Olga, "tab-2");

        await tab1.OnConnectedAsync();
        await tab2.OnConnectedAsync();
        Assert.Single(f.Clients.Sent, s => s.Method == "PresenceChanged");
        var online = Assert.IsType<PresenceChangedEvent>(f.Clients.Sent.Single(s => s.Method == "PresenceChanged").Arg);
        Assert.True(online.IsOnline);
        Assert.Equal(f.Olga.Id, online.UserId);
        Assert.True(f.Presence.IsOnline(f.Company.Id, f.Olga.Id));

        await tab1.OnDisconnectedAsync(null);
        Assert.Single(f.Clients.Sent, s => s.Method == "PresenceChanged"); // still has tab 2
        Assert.Null(f.Db.Context.Users.Single(u => u.Id == f.Olga.Id).LastSeenAt);

        await tab2.OnDisconnectedAsync(null);
        var events = f.Clients.Sent.Where(s => s.Method == "PresenceChanged").Select(s => (PresenceChangedEvent)s.Arg!).ToList();
        Assert.Equal(2, events.Count);
        Assert.False(events[1].IsOnline);
        Assert.NotNull(events[1].LastSeenAt);
        Assert.Equal(events[1].LastSeenAt, f.Db.Context.Users.Single(u => u.Id == f.Olga.Id).LastSeenAt);
        Assert.False(f.Presence.IsOnline(f.Company.Id, f.Olga.Id));
    }
}
