using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class SuggestReplyTests
{
    private sealed class FakeGemini : IGeminiClient
    {
        public string Reply { get; set; } = """{"suggestions":["Sure, here is the price.","Let me check.","Thanks!"]}""";
        public Exception? Fail { get; set; }
        public string? LastPrompt { get; private set; }

        public Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
        {
            LastPrompt = prompt;
            return Fail is not null ? throw Fail : Task.FromResult(Reply);
        }
    }

    private sealed class FakeUsage : IAiUsageService
    {
        public List<string> Recorded { get; } = [];

        public Task RecordAsync(string companyId, string? userId, string endpoint, int requestCount = 1, int? tokensUsed = null, CancellationToken cancellationToken = default)
        {
            Recorded.Add(endpoint);
            return Task.CompletedTask;
        }

        public Task<BusinessOS.Application.ViewModels.Ai.AiUsageStatsDto> GetUsageAsync(string companyId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class DenyAi : IFeatureAccessService
    {
        public Task<bool> HasFeatureAsync(string companyId, string featureKey, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<IReadOnlyDictionary<string, bool>> GetFeatureFlagsAsync(string companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, bool>>(new Dictionary<string, bool>());
    }

    private static (TestDb Db, Company Company, User User, Conversation Conversation) Seed()
    {
        var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var user = db.Add(new User { CompanyId = company.Id, Name = "U", Email = "u@x.test", Role = Role.Owner });
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna" });
        var conversation = db.Add(new Conversation { CompanyId = company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "1" });
        db.Context.Communications.AddRange(
            new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Direction = CommunicationDirection.Inbound, Content = "How much is the premium plan?", Timestamp = DateTime.UtcNow.AddMinutes(-2) },
            new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Direction = CommunicationDirection.Outbound, Content = "Hi Anna!", Timestamp = DateTime.UtcNow.AddMinutes(-3) },
            new Communication { CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Direction = CommunicationDirection.Inbound, Content = "secret deleted text", DeletedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow.AddMinutes(-1) });
        db.Context.SaveChanges();
        db.TenantContext.Set(company.Id, Role.Owner, null);
        return (db, company, user, conversation);
    }

    private static SuggestReplyService Service(TestDb db, IGeminiClient gemini, FakeUsage usage, IFeatureAccessService? access = null, Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null) =>
        new(db.Context, gemini, access ?? new NoopFeatureAccessService(), usage, cache ?? new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()), NullLogger<SuggestReplyService>.Instance);

    [Fact]
    public async Task Suggests_UsingOnlyVisibleMessages_RecordsUsage()
    {
        var (db, company, user, conversation) = Seed();
        using var _ = db;
        var gemini = new FakeGemini();
        var usage = new FakeUsage();

        var result = await Service(db, gemini, usage).SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id, "mention the discount"));

        Assert.Equal(3, result.Suggestions.Count);
        Assert.Contains("How much is the premium plan?", gemini.LastPrompt);
        Assert.Contains("mention the discount", gemini.LastPrompt);
        Assert.DoesNotContain("secret deleted text", gemini.LastPrompt);
        Assert.Equal(["suggest-reply"], usage.Recorded);
    }

    [Fact]
    public async Task PlanWithoutAi_Is403_NothingIsSentToTheModel()
    {
        var (db, company, user, conversation) = Seed();
        using var _ = db;
        var gemini = new FakeGemini();

        await Assert.ThrowsAsync<ForbiddenException>(() => Service(db, gemini, new FakeUsage(), new DenyAi()).SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id)));

        Assert.Null(gemini.LastPrompt);
    }

    [Fact]
    public async Task UnknownConversation_NoInboundMessage_AndBadModelOutput_AreHandled()
    {
        var (db, company, user, conversation) = Seed();
        using var _ = db;
        var gemini = new FakeGemini();
        var service = Service(db, gemini, new FakeUsage());

        await Assert.ThrowsAsync<NotFoundException>(() => service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest("missing")));

        gemini.Reply = "not json";
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id)));

        gemini.Fail = new ExternalServiceException("quota") { ProviderStatusCode = 429, RetryAfterSeconds = 30 };
        await Assert.ThrowsAsync<RateLimitedException>(() => service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id)));

        var empty = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "a", ExternalThreadId = "2" });
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(empty.Id)));
        Assert.Equal("nothing_to_reply_to", ex.Code);
    }

    [Fact]
    public async Task SameConversationAndLastMessage_ReusesTheSuggestions_WithoutAnotherModelCallOrUsage()
    {
        var (db, company, user, conversation) = Seed();
        using var _ = db;
        var gemini = new CountingGemini();
        var usage = new FakeUsage();
        var service = Service(db, gemini, usage);

        var first = await service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id));
        var second = await service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id));
        Assert.Equal((1, first.Suggestions), (gemini.Calls, second.Suggestions));
        Assert.Equal(["suggest-reply"], usage.Recorded);

        // A different guidance text is a different question; a new customer message invalidates the cached answer.
        await service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id, "be brief"));
        Assert.Equal(2, gemini.Calls);
        db.Context.Communications.Add(new Communication { CompanyId = company.Id, ContactId = conversation.ContactId!, ConversationId = conversation.Id, Direction = CommunicationDirection.Inbound, Content = "And shipping?", Timestamp = DateTime.UtcNow });
        db.Context.SaveChanges();
        await service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id));
        Assert.Equal(3, gemini.Calls);
    }

    [Fact]
    public async Task GeminiQuota429_IsAClassified429WithRetryAfter_AndIsNotCached()
    {
        var (db, company, user, conversation) = Seed();
        using var _ = db;
        var gemini = new CountingGemini { Fail = new RateLimitedException("quota", 37) };
        var service = Service(db, gemini, new FakeUsage());

        var error = await Assert.ThrowsAsync<RateLimitedException>(() => service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id)));
        gemini.Fail = null;
        var ok = await service.SuggestAsync(company.Id, user.Id, new SuggestReplyRequest(conversation.Id));

        Assert.Equal(37, error.RetryAfterSeconds);
        Assert.Equal(3, ok.Suggestions.Count);
    }

    [Fact]
    public void GeminiRetryAfter_ComesFromHeader_RetryInfo_Message_OrTheDailyReset()
    {
        var withHeader = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        withHeader.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
        var plain = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        var noon = new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(12, BusinessOS.Infrastructure.Ai.GeminiClient.RetryAfterSeconds(withHeader, "{}"));
        Assert.Equal(14, BusinessOS.Infrastructure.Ai.GeminiClient.RetryAfterSeconds(plain, """{"error":{"details":[{"retryDelay":"13.2s"}]}}"""));
        Assert.Equal(9, BusinessOS.Infrastructure.Ai.GeminiClient.RetryAfterSeconds(plain, "quota exceeded. Please retry in 8.4s."));
        Assert.Equal(20 * 3600, BusinessOS.Infrastructure.Ai.GeminiClient.RetryAfterSeconds(plain, "GenerateRequestsPerDayPerProjectPerModel-FreeTier", noon));
        Assert.Equal(60, BusinessOS.Infrastructure.Ai.GeminiClient.RetryAfterSeconds(plain, "{}"));
    }

    private sealed class CountingGemini : IGeminiClient
    {
        public int Calls { get; private set; }
        public Exception? Fail { get; set; }

        public Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Fail is not null ? throw Fail : Task.FromResult("""{"suggestions":["A","B","C"]}""");
        }
    }

    [Fact]
    public void Parse_AcceptsObjectOrArray_DedupesAndCapsAtThree()
    {
        Assert.Equal(["a", "b"], SuggestReplyService.Parse("""{"suggestions":["a"," b ","a"]}"""));
        Assert.Equal(["x", "y", "z"], SuggestReplyService.Parse("""["x","y","z","w"]"""));
        Assert.Empty(SuggestReplyService.Parse("""{"other":1}"""));
    }
}
