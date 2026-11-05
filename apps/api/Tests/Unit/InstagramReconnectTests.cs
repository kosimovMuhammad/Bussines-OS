using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Domain.Entities;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// An inactive (token expired / disconnected) Instagram row must never block reconnecting.
public class InstagramReconnectTests
{
    [Fact]
    public async Task Reconnect_SameCompany_ReactivatesTheSameRow_SoConversationsStayAttached()
    {
        using var db = new TestDb();
        var company = Company(db);
        var old = Account(db, company.Id, "ig-1", active: false);
        var conversation = db.Add(new Conversation
        {
            CompanyId = company.Id, Channel = BusinessOS.Domain.Enums.CommunicationChannel.Instagram,
            ChannelAccountId = old.Id, ExternalThreadId = "customer-1",
        });
        var (service, _) = Build(db, "ig-1");

        var dto = await service.ConnectAccountAsync(company.Id, new ConnectInstagramAccountRequest("token"));

        Assert.Equal(old.Id, dto.Id);
        Assert.True(dto.IsActive);
        Assert.Single(db.Context.InstagramAccounts);
        Assert.Equal(old.Id, db.Context.Conversations.Single(c => c.Id == conversation.Id).ChannelAccountId);
    }

    [Fact]
    public async Task Connect_InactiveRowInAnotherCompany_DoesNotBlock_AndIsLeftUntouched()
    {
        using var db = new TestDb();
        var mine = Company(db);
        var theirs = Company(db);
        var stale = Account(db, theirs.Id, "ig-1", active: false);
        var (service, _) = Build(db, "ig-1");

        var dto = await service.ConnectAccountAsync(mine.Id, new ConnectInstagramAccountRequest("token"));

        Assert.NotEqual(stale.Id, dto.Id);
        Assert.True(dto.IsActive);
        Assert.Equal(2, db.Context.InstagramAccounts.Count());
        Assert.False(db.Context.InstagramAccounts.Single(a => a.Id == stale.Id).IsActive);
    }

    [Fact]
    public async Task Connect_ActiveRowInAnotherCompany_IsRejectedWithTranslatableCode()
    {
        using var db = new TestDb();
        var mine = Company(db);
        var theirs = Company(db);
        Account(db, theirs.Id, "ig-1", active: true);
        var (service, _) = Build(db, "ig-1");

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => service.ConnectAccountAsync(mine.Id, new ConnectInstagramAccountRequest("token")));

        Assert.Equal("instagram_account_already_connected", ex.Code);
        Assert.Equal(409, ex.StatusCode);
        Assert.Single(db.Context.InstagramAccounts);
    }

    private static Company Company(TestDb db) => db.Add(new Company { Name = "Co" + Guid.NewGuid().ToString("N")[..6] });

    private static InstagramAccount Account(TestDb db, string companyId, string igId, bool active) => db.Add(new InstagramAccount
    {
        CompanyId = companyId, InstagramBusinessAccountId = igId, Username = "acme", EncryptedAccessToken = "x", IsActive = active,
    });

    private static (InstagramService Service, FakeInstagramApiClient Client) Build(TestDb db, string igId)
    {
        var client = new FakeInstagramApiClient { NextAccountInfo = new InstagramUserInfo("app-scoped-" + igId, igId, "acme", null) };
        var service = new InstagramService(
            db.Context, client, new FakeTokenCipher(), new FakeOAuthStateService(), new FakeRealtimeNotifier(),
            new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
            NullLogger<InstagramService>.Instance, new AuditLogService(db.Context), new SqliteUniqueViolationDetector());
        return (service, client);
    }
}
