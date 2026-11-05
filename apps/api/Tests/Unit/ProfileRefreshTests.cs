using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Application.ViewModels.Telegram;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class ProfileRefreshTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public FakeTelegramApiClient Telegram { get; } = new();
        public FakeInstagramApiClient Instagram { get; } = new();
        public FakeRemoteImageDownloader Images { get; } = new();
        public FakeFileStorageService Storage { get; } = new();
        public ProfileRefreshService Service { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Service = new ProfileRefreshService(Db.Context, Instagram, Telegram, new FakeTokenCipher(), Images, Storage, NullLogger<ProfileRefreshService>.Instance);
        }

        public (Conversation Conversation, Contact Contact, InstagramAccount Account) InstagramThread(NameSource source = NameSource.Auto, string name = "Instagram 99")
        {
            var account = Db.Add(new InstagramAccount { CompanyId = Company.Id, InstagramBusinessAccountId = "biz", Username = "acme", EncryptedAccessToken = "tok" });
            var contact = Db.Add(new Contact { CompanyId = Company.Id, FirstName = name, NameSource = source });
            var conversation = Db.Add(new Conversation
            {
                CompanyId = Company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Instagram, ChannelAccountId = account.Id, ExternalThreadId = "99",
            });
            return (conversation, contact, account);
        }

        public (Conversation Conversation, Contact Contact) TelegramThread(NameSource source = NameSource.Auto)
        {
            var bot = Db.Add(new TelegramAccount { CompanyId = Company.Id, BotUsername = "b", EncryptedBotToken = "tok" });
            var contact = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Telegram 5", NameSource = source });
            var conversation = Db.Add(new Conversation
            {
                CompanyId = Company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = bot.Id, ExternalThreadId = "5",
            });
            Db.Add(new TelegramChatLink
            {
                CompanyId = Company.Id, TelegramAccountId = bot.Id, ChatId = 5, TelegramUserId = 5, ConversationId = conversation.Id, ContactId = contact.Id,
                TelegramFirstName = "Ann", TelegramLastName = "Lee", TelegramUsername = "annlee",
            });
            return (conversation, contact);
        }

        public Conversation Reload(Conversation c) { Db.Context.ChangeTracker.Clear(); return Db.Context.Conversations.IgnoreQueryFilters().Single(x => x.Id == c.Id); }
        public Contact Reload(Contact c) => Db.Context.Contacts.IgnoreQueryFilters().AsNoTracking().Single(x => x.Id == c.Id);
        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Instagram_StoresProfile_CopiesAvatarIntoOurStorage_AndRenamesAutoContact()
    {
        using var f = new Fixture();
        var (conversation, contact, _) = f.InstagramThread();
        f.Instagram.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", "https://cdn.test/pic.jpg", true);

        var refreshed = await f.Service.RefreshDueAsync(10);

        Assert.Equal(1, refreshed);
        var c = f.Reload(conversation);
        Assert.Equal(("Jamshed K", "jamshed", true), (c.ExternalDisplayName, c.ExternalUsername, c.IsVerified));
        Assert.NotNull(c.ProfileFetchedAt);
        Assert.StartsWith(f.Company.Id + "/avatars/" + conversation.Id, c.AvatarStorageKey);
        Assert.Equal(c.AvatarStorageKey, Assert.Single(f.Storage.Uploaded));
        Assert.Equal(["https://cdn.test/pic.jpg"], f.Images.Urls);
        Assert.Equal("Jamshed K", f.Reload(contact).FirstName);
    }

    [Fact]
    public async Task ManualNames_AreNeverOverwritten()
    {
        using var f = new Fixture();
        var (_, contact, _) = f.InstagramThread(NameSource.Manual, "Jamshed (VIP client)");
        f.Instagram.NextProfile = new InstagramUserProfile("Someone Else", "x", null, false);

        await f.Service.RefreshDueAsync(10);

        Assert.Equal("Jamshed (VIP client)", f.Reload(contact).FirstName);
    }

    [Fact]
    public async Task Telegram_UsesUpdateFromNames_AndDownloadsTheAvatar()
    {
        using var f = new Fixture();
        var (conversation, contact) = f.TelegramThread();
        f.Telegram.NextProfilePhotoFileId = "file-1";
        f.Telegram.NextDownload = new TelegramDownloadedFile([1, 2, 3], "image/jpeg", "p.jpg");

        await f.Service.RefreshDueAsync(10);

        var c = f.Reload(conversation);
        Assert.Equal(("Ann Lee", "annlee"), (c.ExternalDisplayName, c.ExternalUsername));
        Assert.NotNull(c.AvatarStorageKey);
        var renamed = f.Reload(contact);
        Assert.Equal(("Ann", "Lee"), (renamed.FirstName, renamed.LastName));
    }

    [Fact]
    public async Task Refresh_SkipsFreshProfiles_AndPicksUpStaleOnes_AndReplacesTheOldAvatarFile()
    {
        using var f = new Fixture();
        var (conversation, _, _) = f.InstagramThread();
        conversation.ProfileFetchedAt = DateTime.UtcNow.AddDays(-1);
        conversation.AvatarStorageKey = "old/avatar.jpg";
        f.Db.Context.SaveChanges();
        f.Instagram.NextProfile = new InstagramUserProfile("N", "u", "https://cdn.test/p.jpg", false);

        Assert.Equal(0, await f.Service.RefreshDueAsync(10));
        Assert.Equal(0, f.Instagram.ProfileCalls);

        f.Db.Context.Conversations.Single().ProfileFetchedAt = DateTime.UtcNow.AddDays(-8);
        f.Db.Context.SaveChanges();
        Assert.Equal(1, await f.Service.RefreshDueAsync(10));
        Assert.Equal(["old/avatar.jpg"], f.Storage.Deleted);
    }

    [Fact]
    public async Task ProviderErrors_AreClassified_AndBackedOff_WithoutAbortingTheBatch()
    {
        using var f = new Fixture();
        var (conversation, _, _) = f.InstagramThread();

        // Timeout -> exponential back-off, attempt counted, nothing marked fetched.
        f.Instagram.NextProfileException = new ExternalServiceException("slow") { IsTimeout = true };
        await f.Service.RefreshDueAsync(10);
        var c = f.Reload(conversation);
        Assert.Equal(1, c.ProfileFetchAttempts);
        Assert.Null(c.ProfileFetchedAt);
        Assert.True(c.ProfileNextAttemptAt > DateTime.UtcNow);

        // Not due again until ProfileNextAttemptAt.
        f.Instagram.NextProfileException = null;
        Assert.Equal(0, await f.Service.RefreshDueAsync(10));

        // 429 honours Retry-After; 401 waits for a reconnect; 400 (no consent) is parked until the weekly refresh.
        foreach (var (status, retry) in new[] { (429, 120), (401, 0) })
        {
            f.Db.Context.Conversations.Single().ProfileNextAttemptAt = null;
            f.Db.Context.SaveChanges();
            f.Instagram.NextProfileException = new ExternalServiceException("x") { ProviderStatusCode = status, RetryAfterSeconds = retry == 0 ? null : retry };
            await f.Service.RefreshDueAsync(10);
            var after = f.Reload(conversation);
            Assert.True(after.ProfileNextAttemptAt > DateTime.UtcNow.AddSeconds(status == 429 ? 60 : 3600));
            Assert.Null(after.ProfileFetchedAt);
        }

        f.Db.Context.Conversations.Single().ProfileNextAttemptAt = null;
        f.Db.Context.SaveChanges();
        f.Instagram.NextProfileException = new ExternalServiceException("consent") { ProviderStatusCode = 400 };
        await f.Service.RefreshDueAsync(10);
        var parked = f.Reload(conversation);
        Assert.NotNull(parked.ProfileFetchedAt);
        Assert.Null(parked.ProfileNextAttemptAt);
    }

    [Fact]
    public async Task InactiveAccount_IsDeferredADay_NotRetriedInATightLoop()
    {
        using var f = new Fixture();
        var (conversation, _, account) = f.InstagramThread();
        account.IsActive = false;
        f.Db.Context.SaveChanges();

        await f.Service.RefreshDueAsync(10);
        var c = f.Reload(conversation);

        Assert.Equal(0, f.Instagram.ProfileCalls);
        Assert.True(c.ProfileNextAttemptAt > DateTime.UtcNow.AddHours(23));
    }

    [Fact]
    public void Backoff_GrowsExponentially_CappedAtSixHours()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), ProfileRefreshService.Backoff(0));
        Assert.Equal(TimeSpan.FromMinutes(20), ProfileRefreshService.Backoff(2));
        Assert.Equal(TimeSpan.FromHours(6), ProfileRefreshService.Backoff(20));
    }

    [Fact]
    public void WhatsAppWebhookParser_ReadsProfileNameFromContacts()
    {
        const string json = """
            {"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"pn"},
              "contacts":[{"profile":{"name":"Sheena Nelson"},"wa_id":"992900000001"}],
              "messages":[{"from":"992900000001","id":"wamid.1","timestamp":"1700000000","text":{"body":"hi"}}]}}]}]}
            """;

        var message = Assert.Single(WhatsAppWebhookParser.ExtractIncomingMessages(json));

        Assert.Equal("Sheena Nelson", message.ProfileName);
    }
}
