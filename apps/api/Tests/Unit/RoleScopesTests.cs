using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Migrations;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Who sees which chat (RoleScopes) and what each system role may do by default (SystemRoles).
public class RoleScopesTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Ali { get; }
        public User Bona { get; }
        public Conversation AlisChat { get; }
        public Conversation BonasChat { get; }
        public Conversation Unassigned { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Ali = Db.Add(new User { CompanyId = Company.Id, Name = "Ali", Email = "ali@x.test", Role = Role.Sales });
            Bona = Db.Add(new User { CompanyId = Company.Id, Name = "Bona", Email = "bona@x.test", Role = Role.Support });
            var contact = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Customer" });
            AlisChat = Chat("ali", contact.Id, Ali.Id);
            BonasChat = Chat("bona", contact.Id, Bona.Id);
            Unassigned = Chat("queue", contact.Id, null);
            foreach (var c in new[] { AlisChat, BonasChat, Unassigned })
            {
                Db.Add(new Communication
                {
                    CompanyId = Company.Id, ContactId = contact.Id, ConversationId = c.Id, Channel = CommunicationChannel.Telegram,
                    Direction = CommunicationDirection.Inbound, Content = "msg " + c.ExternalThreadId, Timestamp = DateTime.UtcNow,
                });
            }

            Db.Context.ChangeTracker.Clear();
        }

        private Conversation Chat(string thread, string contactId, string? assignee) => Db.Add(new Conversation
        {
            CompanyId = Company.Id, ContactId = contactId, Channel = CommunicationChannel.Telegram, ChannelAccountId = "bot",
            ExternalThreadId = thread, AssignedUserId = assignee,
        });

        public void As(Role role, string? userId) => Db.TenantContext.Set(Company.Id, role, null, userId);

        public void Dispose() => Db.Dispose();
    }

    [Theory]
    [InlineData(Role.Sales)]
    [InlineData(Role.Support)]
    [InlineData(Role.Employee)]
    public void Agent_SeesOwnChatsAndTheUnassignedQueue_NotAColleaguesChat(Role role)
    {
        using var f = new Fixture();
        f.As(role, f.Ali.Id);

        var visible = f.Db.Context.Conversations.Select(c => c.Id).ToHashSet();

        Assert.Equal(new HashSet<string> { f.AlisChat.Id, f.Unassigned.Id }, visible);
    }

    [Fact]
    public void Agent_CannotReadAColleaguesMessages_ThroughTheMessagesTable()
    {
        using var f = new Fixture();
        f.As(Role.Sales, f.Ali.Id);

        var contents = f.Db.Context.Communications.Select(m => m.Content).OrderBy(c => c).ToList();

        Assert.Equal(["msg ali", "msg queue"], contents);
    }

    [Theory]
    [InlineData(Role.Owner)]
    [InlineData(Role.Admin)]
    [InlineData(Role.Manager)]
    [InlineData(Role.ReadOnly)]
    public void Supervisors_SeeEveryChat(Role role)
    {
        using var f = new Fixture();
        f.As(role, "someone-else");

        Assert.Equal(3, f.Db.Context.Conversations.Count());
        Assert.Equal(3, f.Db.Context.Communications.Count());
    }

    [Fact]
    public async Task HubAccess_FollowsTheSameAgentRule()
    {
        using var f = new Fixture();
        var access = new ConversationAccess(f.Db.Context);

        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Sales, null, f.AlisChat.Id, default, f.Ali.Id));
        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Sales, null, f.Unassigned.Id, default, f.Ali.Id));
        Assert.False(await access.CanAccessAsync(f.Company.Id, Role.Sales, null, f.BonasChat.Id, default, f.Ali.Id));
        Assert.False(await access.CanAccessAsync(f.Company.Id, Role.Sales, null, f.AlisChat.Id)); // no user id: fail closed
        Assert.True(await access.CanAccessAsync(f.Company.Id, Role.Manager, null, f.BonasChat.Id, default, f.Ali.Id));
    }

    [Fact]
    public void Manager_WorksTheCrmAndInbox_ButHasNoBillingOrAdminAreas()
    {
        var keys = SystemRoles.DefaultPermissionKeys(SystemRoles.Manager).ToHashSet();

        Assert.Superset(new HashSet<string> { "contacts.update", "deals.create", "deals.delete", "communications.create", "telegram.create", "tasks.update", "invoices.create", "users.read" }, keys);
        Assert.DoesNotContain(keys, k => k.StartsWith("billing.") || k.StartsWith("apikeys.") || k.StartsWith("rbac.") || k.StartsWith("webhooks.") || k.StartsWith("audit."));
    }

    [Fact]
    public void Member_WorksOwnCustomers_NeverDeletes_NoAdminAreas()
    {
        var keys = SystemRoles.DefaultPermissionKeys(SystemRoles.Member).ToHashSet();

        Assert.Superset(new HashSet<string> { "contacts.create", "contacts.update", "deals.update", "communications.create", "instagram.create", "tasks.create", "ai.create" }, keys);
        Assert.DoesNotContain(keys, k => k.EndsWith(".delete"));
        Assert.DoesNotContain(keys, k => k.StartsWith("billing.") || k.StartsWith("apikeys.") || k.StartsWith("rbac.") || k.StartsWith("webhooks.") || k.StartsWith("audit.") || k.StartsWith("automation."));
        Assert.DoesNotContain("invoices.create", keys);
    }

    [Fact]
    public void ReadOnly_ChangesNothing_ExceptItsOwnProfileAndNotifications()
    {
        var writes = SystemRoles.DefaultPermissionKeys(SystemRoles.ReadOnly).Where(k => !k.EndsWith(".read")).ToList();

        Assert.Equal(["notifications.update", "profile.update"], writes.OrderBy(k => k));
    }

    [Fact]
    public void Migration_ResetsSystemRoles_AndLeavesCustomRolesAlone()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        foreach (var key in new[] { "contacts.read", "contacts.update", "contacts.delete", "billing.read", "apikeys.read" })
        {
            db.Add(new Permission { Key = key, Module = key.Split('.')[0] });
        }

        var manager = db.Add(new RbacRole { CompanyId = company.Id, Name = SystemRoles.Manager, IsSystemRole = true });
        var member = db.Add(new RbacRole { CompanyId = company.Id, Name = SystemRoles.Member, IsSystemRole = true });
        var custom = db.Add(new RbacRole { CompanyId = company.Id, Name = "Cashier", IsSystemRole = false });
        var billing = db.Context.Permissions.Single(p => p.Key == "billing.read");
        foreach (var role in new[] { manager, member, custom })
        {
            db.Add(new RolePermission { RoleId = role.Id, PermissionId = billing.Id, CompanyId = company.Id });
        }

        foreach (var statement in RoleDefaultsSql.Statements())
        {
            db.Context.Database.ExecuteSqlRaw(statement);
        }

        foreach (var statement in RoleDefaultsSql.Statements())
        {
            db.Context.Database.ExecuteSqlRaw(statement); // idempotent
        }

        db.Context.ChangeTracker.Clear();
        string[] KeysOf(RbacRole r) => db.Context.RolePermissions.IgnoreQueryFilters().Where(rp => rp.RoleId == r.Id)
            .Select(rp => rp.Permission.Key).OrderBy(k => k).ToArray();

        Assert.Equal(["contacts.delete", "contacts.read", "contacts.update"], KeysOf(manager));
        Assert.Equal(["contacts.read", "contacts.update"], KeysOf(member));
        Assert.Equal(["billing.read"], KeysOf(custom));
    }
}
