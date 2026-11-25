using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Instagram;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Regression: a new Instagram customer showed up as "Instagram <id>" until the 2-minute profile job ran
// (and, in the UI, until a hard reload). The profile is now fetched right after the first inbound message.
public class InstagramImmediateProfileTests
{
    private const string Professional = "17841400000000001";
    private const string Customer = "17900000000000001";

    private sealed class CapturingQueue : IBackgroundTaskQueue
    {
        public List<Func<IServiceProvider, CancellationToken, ValueTask>> Items { get; } = [];

        public ValueTask QueueAsync(Func<IServiceProvider, CancellationToken, ValueTask> workItem)
        {
            Items.Add(workItem);
            return ValueTask.CompletedTask;
        }

        public ValueTask<Func<IServiceProvider, CancellationToken, ValueTask>> DequeueAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingEvents : IChatEventPublisher
    {
        public List<string> ProfileUpdated { get; } = [];
        public Task MessageAsync(string name, string companyId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReactionsAsync(string companyId, string messageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ConversationAsync(string name, string companyId, string conversationId, object payload, CancellationToken cancellationToken = default, string? previousAssigneeId = null) => Task.CompletedTask;

        public Task ProfileUpdatedAsync(string companyId, string conversationId, CancellationToken cancellationToken = default)
        {
            ProfileUpdated.Add(conversationId);
            return Task.CompletedTask;
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public FakeInstagramApiClient Client { get; } = new() { UniqueIds = true };
        public CapturingQueue Queue { get; } = new();
        public RecordingEvents Events { get; } = new();
        public InstagramService Instagram { get; }
        public ProfileRefreshService Profiles { get; }
        public IServiceProvider Services { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Db.Add(new InstagramAccount
            {
                CompanyId = Company.Id, InstagramBusinessAccountId = Professional, Username = "acme_shop",
                EncryptedAccessToken = new FakeTokenCipher().Encrypt("token"),
            });

            Instagram = new InstagramService(
                Db.Context, Client, new FakeTokenCipher(), new FakeOAuthStateService(), new FakeRealtimeNotifier(),
                new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
                NullLogger<InstagramService>.Instance, new AuditLogService(Db.Context), new SqliteUniqueViolationDetector(),
                backgroundQueue: Queue);
            Profiles = new ProfileRefreshService(Db.Context, Client, new FakeTelegramApiClient(), new FakeTokenCipher(),
                new FakeRemoteImageDownloader(), new FakeFileStorageService(), NullLogger<ProfileRefreshService>.Instance, Events);
            Services = new ServiceCollection().AddSingleton<IProfileRefreshService>(Profiles).BuildServiceProvider();
        }

        public async Task RunQueuedAsync()
        {
            foreach (var item in Queue.Items.ToList())
            {
                await item(Services, CancellationToken.None);
            }

            Queue.Items.Clear();
        }

        public Contact OnlyContact()
        {
            Db.Context.ChangeTracker.Clear();
            return Db.Context.Contacts.IgnoreQueryFilters().AsNoTracking().Single();
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task NewCustomer_ProfileIsFetchedRightAway_AndContactProfileUpdatedIsPublished()
    {
        using var f = new Fixture();
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", null, false);

        await f.Instagram.ProcessWebhookAsync(Payload());

        Assert.StartsWith("Instagram ", f.OnlyContact().FirstName); // placeholder until the profile arrives
        Assert.Single(f.Queue.Items);

        await f.RunQueuedAsync();

        Assert.Equal(1, f.Client.ProfileCalls);
        Assert.Equal("Jamshed K", f.OnlyContact().FirstName);
        var conversation = f.Db.Context.Conversations.IgnoreQueryFilters().AsNoTracking().Single();
        Assert.Equal(("Jamshed K", "jamshed"), (conversation.ExternalDisplayName, conversation.ExternalUsername));
        Assert.NotNull(conversation.ProfileFetchedAt);
        Assert.Equal([conversation.Id], f.Events.ProfileUpdated);
    }

    [Fact]
    public async Task KnownCustomer_SecondMessage_DoesNotFetchAgain()
    {
        using var f = new Fixture();
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", null, false);
        await f.Instagram.ProcessWebhookAsync(Payload());
        await f.RunQueuedAsync();

        await f.Instagram.ProcessWebhookAsync(Payload());

        Assert.Empty(f.Queue.Items);
        Assert.Equal(1, f.Client.ProfileCalls);
    }

    // Regression: a customer wrote with no profile photo, then set one - the CRM kept showing no photo for a week.
    [Fact]
    public async Task PhotoSetAfterTheFirstMessage_ShowsUpWithTheirNextMessageAfterAnHour()
    {
        using var f = new Fixture();
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", null, false);
        await f.Instagram.ProcessWebhookAsync(Payload());
        await f.RunQueuedAsync();
        var conversation = f.Db.Context.Conversations.IgnoreQueryFilters().Single();
        Assert.Null(conversation.AvatarStorageKey);

        conversation.ProfileFetchedAt = DateTime.UtcNow.AddHours(-2);
        f.Db.Context.SaveChanges();
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", "https://cdn.test/pic.jpg", false);

        await f.Instagram.ProcessWebhookAsync(Payload());
        await f.RunQueuedAsync();

        Assert.Equal(2, f.Client.ProfileCalls);
        f.Db.Context.ChangeTracker.Clear();
        Assert.NotNull(f.Db.Context.Conversations.IgnoreQueryFilters().AsNoTracking().Single().AvatarStorageKey);
    }

    [Fact]
    public async Task RefreshNow_FetchesEvenAProfileThatWasJustFetched()
    {
        using var f = new Fixture();
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", null, false);
        await f.Instagram.ProcessWebhookAsync(Payload());
        await f.RunQueuedAsync();
        var id = f.Db.Context.Conversations.IgnoreQueryFilters().AsNoTracking().Single().Id;
        f.Client.NextProfile = new InstagramUserProfile("Jamshed K", "jamshed", "https://cdn.test/pic.jpg", false);

        Assert.True(await f.Profiles.RefreshNowAsync(f.Company.Id, id));

        Assert.Equal(2, f.Client.ProfileCalls);
        f.Db.Context.ChangeTracker.Clear();
        Assert.NotNull(f.Db.Context.Conversations.IgnoreQueryFilters().AsNoTracking().Single().AvatarStorageKey);
    }

    [Fact]
    public async Task PeriodicJob_LooksAgainAtAProfileWithoutPhotoAfterSixHours_ButNotAtOneWithAPhoto()
    {
        using var f = new Fixture();
        var account = f.Db.Context.InstagramAccounts.IgnoreQueryFilters().Single();
        var sevenHoursAgo = DateTime.UtcNow.AddHours(-7);
        f.Db.Add(new Conversation
        {
            CompanyId = f.Company.Id, Channel = CommunicationChannel.Instagram, ChannelAccountId = account.Id,
            ExternalThreadId = "no-photo", ProfileFetchedAt = sevenHoursAgo,
        });
        f.Db.Add(new Conversation
        {
            CompanyId = f.Company.Id, Channel = CommunicationChannel.Instagram, ChannelAccountId = account.Id,
            ExternalThreadId = "with-photo", ProfileFetchedAt = sevenHoursAgo, AvatarStorageKey = "avatars/x.jpg",
        });

        var refreshed = await f.Profiles.RefreshDueAsync(20);

        Assert.Equal(1, refreshed);
        Assert.Equal(1, f.Client.ProfileCalls);
    }

    [Fact]
    public async Task ProfileApiFailure_DoesNotLoseTheMessage_AndIsLeftForThePeriodicJob()
    {
        using var f = new Fixture();
        f.Client.NextProfileException = new InvalidOperationException("boom");

        await f.Instagram.ProcessWebhookAsync(Payload());
        await f.RunQueuedAsync();

        Assert.Single(f.Db.Context.Communications.IgnoreQueryFilters().AsNoTracking());
        var conversation = f.Db.Context.Conversations.IgnoreQueryFilters().AsNoTracking().Single();
        Assert.Null(conversation.ProfileFetchedAt);
        Assert.NotNull(conversation.ProfileNextAttemptAt); // deferred: RefreshDueAsync retries it later
        Assert.Empty(f.Events.ProfileUpdated);
    }

    [Fact]
    public async Task RefreshConversation_SkipsAThreadThatWasAlreadyFetched()
    {
        using var f = new Fixture();
        var account = f.Db.Context.InstagramAccounts.IgnoreQueryFilters().Single();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Typed Name", NameSource = NameSource.Auto });
        var conversation = f.Db.Add(new Conversation
        {
            CompanyId = f.Company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Instagram,
            ChannelAccountId = account.Id, ExternalThreadId = Customer, ProfileFetchedAt = DateTime.UtcNow,
        });

        var refreshed = await f.Profiles.RefreshConversationAsync(f.Company.Id, conversation.Id);

        Assert.False(refreshed);
        Assert.Equal(0, f.Client.ProfileCalls);
    }

    private static string Payload()
    {
        var mid = Guid.NewGuid().ToString("N");
        return $$$"""
            {"object":"instagram","entry":[{"id":"{{{Professional}}}","time":1700000000,"messaging":[
              {"sender":{"id":"{{{Customer}}}"},"recipient":{"id":"{{{Professional}}}"},"timestamp":1700000000000,
               "message":{"mid":"mid.{{{mid}}}","text":"hello","is_echo":false}}
            ]}]}
            """;
    }
}
