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

    private static SuggestReplyService Service(TestDb db, FakeGemini gemini, FakeUsage usage, IFeatureAccessService? access = null) =>
        new(db.Context, gemini, access ?? new NoopFeatureAccessService(), usage, NullLogger<SuggestReplyService>.Instance);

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
    public void Parse_AcceptsObjectOrArray_DedupesAndCapsAtThree()
    {
        Assert.Equal(["a", "b"], SuggestReplyService.Parse("""{"suggestions":["a"," b ","a"]}"""));
        Assert.Equal(["x", "y", "z"], SuggestReplyService.Parse("""["x","y","z","w"]"""));
        Assert.Empty(SuggestReplyService.Parse("""{"other":1}"""));
    }
}
