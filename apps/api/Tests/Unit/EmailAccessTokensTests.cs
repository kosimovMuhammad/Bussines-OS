using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Regression: chat emails failed with "provider_unauthorized" forever because the Gmail access token (valid ~1 h) was
// never refreshed when sending, and the provider's 401 came back as an HTTP 401 that the frontend read as "session
// expired" (refresh + retry loop).
public class EmailAccessTokensTests
{
    private sealed class Inbox : IEmailInboxClient
    {
        public OAuthProvider Provider => OAuthProvider.Google;
        public int Refreshes { get; private set; }
        public Exception? RefreshFails { get; set; }

        public Task<EmailSyncPage> SyncAsync(string accessToken, string? cursor, int maxMessages, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OAuthTokenResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
        {
            Refreshes++;
            return RefreshFails is not null
                ? Task.FromException<OAuthTokenResult>(RefreshFails)
                : Task.FromResult(new OAuthTokenResult($"fresh-{Refreshes}", null, DateTime.UtcNow.AddHours(1)));
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Inbox Inbox { get; } = new();
        public OAuthConnection Gmail { get; }
        public EmailAccessTokens Tokens { get; }

        public Fixture(DateTime expiresAt)
        {
            var company = Db.Add(new Company { Name = "Acme" });
            var user = Db.Add(new User { CompanyId = company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
            Gmail = Db.Add(new OAuthConnection
            {
                CompanyId = company.Id, UserId = user.Id, Provider = OAuthProvider.Google,
                EncryptedAccessToken = "enc:old", EncryptedRefreshToken = "enc:refresh", ExpiresAt = expiresAt,
            });
            Tokens = new EmailAccessTokens(Db.Context, [Inbox], new FakeTokenCipher());
        }

        public OAuthConnection Reload()
        {
            Db.Context.ChangeTracker.Clear();
            return Db.Context.OAuthConnections.IgnoreQueryFilters().Single(c => c.Id == Gmail.Id);
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task AnExpiredToken_IsRefreshedAndStored_BeforeUse()
    {
        using var f = new Fixture(DateTime.UtcNow.AddDays(-11)); // the real case: expired eleven days ago

        var token = await f.Tokens.GetAsync(f.Gmail);

        Assert.Equal("fresh-1", token);
        var saved = f.Reload();
        Assert.Equal("enc:fresh-1", saved.EncryptedAccessToken);
        Assert.True(saved.ExpiresAt > DateTime.UtcNow.AddMinutes(30));
    }

    [Fact]
    public async Task AValidToken_IsUsedAsIs_UnlessARefreshIsForced()
    {
        using var f = new Fixture(DateTime.UtcNow.AddMinutes(40));

        Assert.Equal("old", await f.Tokens.GetAsync(f.Gmail));
        Assert.Equal(0, f.Inbox.Refreshes);

        Assert.Equal("fresh-1", await f.Tokens.GetAsync(f.Gmail, forceRefresh: true));
    }

    [Fact]
    public async Task ARefusedRefreshToken_AsksToReconnect_With422NotA401()
    {
        using var f = new Fixture(DateTime.UtcNow.AddDays(-11));
        f.Inbox.RefreshFails = new ExternalServiceException("Google rejected the refresh token") { ProviderStatusCode = 401 };

        var ex = await Assert.ThrowsAsync<ProviderUnauthorizedException>(() => f.Tokens.GetAsync(f.Gmail));

        Assert.Equal(("provider_unauthorized", 422, "Gmail"), (ex.Code, ex.StatusCode, ex.Channel));
        Assert.Equal(EmailAccessTokens.ReconnectRequired, f.Reload().EmailSyncError);
    }

    [Fact]
    public async Task Settings_ShowsARevokedGmailAsNeedsReconnect_NotAsActive()
    {
        using var f = new Fixture(DateTime.UtcNow.AddDays(-11));
        f.Inbox.RefreshFails = new ExternalServiceException("Google rejected the refresh token") { ProviderStatusCode = 401 };
        await Assert.ThrowsAsync<ProviderUnauthorizedException>(() => f.Tokens.GetAsync(f.Gmail));
        var company = new CompanyService(f.Db.Context, new AuditLogService(f.Db.Context), new FakePasswordHasher(), new FakeCompanyDataPurger());

        var status = (await company.GetIntegrationsAsync(f.Gmail.CompanyId)).Gmail;

        Assert.Equal((true, true), (status.Connected, status.NeedsReconnect));
    }

    [Fact]
    public void AProviderAuthFailure_IsNeverReportedAsTheUsersOwnHttp401()
    {
        var mapped = ExternalSendErrorMapper.Map("Gmail", new ExternalServiceException("bad token") { ProviderStatusCode = 401 });

        var coded = Assert.IsType<ProviderUnauthorizedException>(mapped);
        Assert.Equal(422, coded.StatusCode);
        Assert.IsNotType<UnauthorizedAppException>(mapped);
    }
}
