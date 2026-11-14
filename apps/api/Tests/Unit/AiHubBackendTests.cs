using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Ai;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using BusinessOS.WebApi.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// AI Hub backend: the numbers behind "ask your data", the assistant's facts and the forecast come from the database;
// the whole-chat summary parses the model's JSON.
public class AiHubBackendTests
{
    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "BusinessOS";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ScriptedGemini(params string[] answers) : IGeminiClient
    {
        private int next;
        public List<string> Prompts { get; } = [];

        public Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
        {
            Prompts.Add(prompt);
            AiTokenMeter.Add(100);
            return Task.FromResult(answers[Math.Min(next++, answers.Length - 1)]);
        }
    }

    private sealed class Usage : IAiUsageService
    {
        public List<(string Endpoint, int Requests, int? Tokens)> Rows { get; } = [];

        public Task RecordAsync(string companyId, string? userId, string endpoint, int requestCount = 1, int? tokensUsed = null, CancellationToken cancellationToken = default)
        {
            Rows.Add((endpoint, requestCount, tokensUsed));
            return Task.CompletedTask;
        }

        public Task<AiUsageStatsDto> GetUsageAsync(string companyId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class AllFeatures : IFeatureAccessService
    {
        public Task<bool> HasFeatureAsync(string companyId, string featureKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<string, bool>> GetFeatureFlagsAsync(string companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, bool>>(new Dictionary<string, bool>());
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public BusinessDataQueries Data { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "o@acme.test", Role = Role.Owner });
            new DemoDataSeeder(Db.Context, new FakePasswordHasher(), new Env()).SeedAsync(Company.Id).GetAwaiter().GetResult();
            Db.Context.ChangeTracker.Clear();
            Data = new BusinessDataQueries(Db.Context);
        }

        public AiService Ai(IGeminiClient gemini, IAiUsageService usage) =>
            new(Db.Context, new NoopBackgroundTaskQueue(), gemini, new FakeFileStorageService(), null!, usage, new AllFeatures(), Data);

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task RevenueByMonth_SumsPaymentsPerMonth_AndMatchesTheTotal()
    {
        using var f = new Fixture();

        var answer = await f.Data.RevenueByMonthAsync(f.Company.Id, 12, default);

        var allPayments = f.Db.Context.Payments.IgnoreQueryFilters().Where(p => p.PaidAt >= DateTime.UtcNow.AddMonths(-11).AddDays(-31)).Sum(p => p.Amount);
        Assert.Equal(12, answer.Series.Count);
        Assert.True(answer.Series.Sum(s => s.Value) > 0);
        Assert.True(answer.Series.Sum(s => s.Value) <= allPayments);
        Assert.Equal(answer.Series[^1].Value, answer.Headline);
        Assert.Equal(12, answer.Rows.Count);
    }

    [Fact]
    public async Task RevenueByBranch_AndUnpaidInvoices_AreComputedFromTheData()
    {
        using var f = new Fixture();

        var byBranch = await f.Data.RevenueByBranchAsync(f.Company.Id, 12, default);
        var unpaid = await f.Data.UnpaidInvoicesAsync(f.Company.Id, 0, default);

        Assert.Contains(byBranch.Series, s => s.Label is "Душанбе" or "Хуҷанд" or "Бохтар");
        Assert.Equal(byBranch.Series.Sum(s => s.Value), byBranch.Headline);
        Assert.True(unpaid.Headline > 0);
        Assert.All(unpaid.Rows, r => Assert.StartsWith("DEMO-", r[0]));
    }

    [Fact]
    public async Task AskYourData_ModelPicksTheReport_NumbersComeFromTheDatabase()
    {
        using var f = new Fixture();
        var gemini = new ScriptedGemini("""{"report":"revenue_by_month","months":6}""", "Выручка растёт.");
        var usage = new Usage();
        var result = f.Db.Add(new AiQueryResult { CompanyId = f.Company.Id, Question = "Выручка по месяцам за полгода" });

        await f.Ai(gemini, usage).ProcessQueryAsync(result.Id);

        f.Db.Context.ChangeTracker.Clear();
        var saved = f.Db.Context.AiQueryResults.IgnoreQueryFilters().Single(r => r.Id == result.Id);
        Assert.Equal(AiJobStatus.Completed, saved.Status);
        Assert.Equal("Выручка растёт.", saved.Answer);
        Assert.Contains("\"report\":\"revenue_by_month\"", saved.ResultRowsJson);
        Assert.Contains("\"series\":[", saved.ResultRowsJson);
        Assert.Contains(usage.Rows, r => r is { Endpoint: "query", Requests: 0, Tokens: 200 }); // real token count, no extra request
    }

    [Fact]
    public async Task Assistant_GetsComputedFacts_AndAnswersInOneCall()
    {
        using var f = new Fixture();
        var gemini = new ScriptedGemini("Выручка Душанбе выше.");
        var usage = new Usage();
        var chat = f.Db.Add(new AiAssistantConversation { CompanyId = f.Company.Id, UserId = f.Owner.Id, Title = "t" });
        f.Db.Add(new AiAssistantMessage { CompanyId = f.Company.Id, ConversationId = chat.Id, Role = AiAssistantRole.User, Content = "Сравни выручку филиалов", Status = AiJobStatus.Completed });
        var reply = f.Db.Add(new AiAssistantMessage { CompanyId = f.Company.Id, ConversationId = chat.Id, Role = AiAssistantRole.Assistant, Content = "", Status = AiJobStatus.Pending });

        await f.Ai(gemini, usage).ProcessAssistantMessageAsync(reply.Id);

        Assert.Single(gemini.Prompts);
        Assert.Contains("revenueThisMonthByBranch", gemini.Prompts[0]);
        Assert.Contains("unpaidInvoices", gemini.Prompts[0]);
        f.Db.Context.ChangeTracker.Clear();
        Assert.Equal(AiJobStatus.Completed, f.Db.Context.AiAssistantMessages.IgnoreQueryFilters().Single(m => m.Id == reply.Id).Status);
    }

    [Fact]
    public async Task ConversationSummary_ReturnsSummarySentimentTasksAndFollowUp()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null, f.Owner.Id);
        var chat = f.Db.Context.Conversations.IgnoreQueryFilters().First(c => c.ChannelAccountId == DemoDataSeeder.ChannelAccount);
        var gemini = new ScriptedGemini("""{"summary":"Клиент готов купить.","sentiment":"Positive","tasks":["Отправить счёт","Подтвердить доставку"],"followUpDate":"2026-11-19"}""");
        var usage = new Usage();

        var summary = await f.Ai(gemini, usage).SummarizeConversationAsync(f.Company.Id, f.Owner.Id, chat.Id);

        Assert.Equal(("Клиент готов купить.", "Positive"), (summary.Summary, summary.Sentiment));
        Assert.Equal(["Отправить счёт", "Подтвердить доставку"], summary.Tasks);
        Assert.Equal(new DateTime(2026, 11, 19), summary.FollowUpDate!.Value.Date);
        Assert.True(summary.MessageCount > 0);
        Assert.Contains(usage.Rows, r => r is { Endpoint: "summarize", Requests: 1, Tokens: 100 });
    }

    [Fact]
    public async Task Forecast_ForAMonth_HasHistoryBandAndChange()
    {
        using var f = new Fixture();
        f.Db.TenantContext.Set(f.Company.Id, Role.Owner, null, f.Owner.Id);

        var forecast = await f.Ai(new ScriptedGemini("x"), new Usage()).GetForecastAsync(f.Company.Id, f.Owner.Id, new AiForecastRequest("month"));

        Assert.Equal(6, forecast.History!.Count);
        Assert.True(forecast.Low <= forecast.EstimatedAmount && forecast.EstimatedAmount <= forecast.High);
        Assert.Equal("month", forecast.PeriodKind);
    }

    [Theory]
    [InlineData("week", true)]
    [InlineData("quarter", true)]
    [InlineData("2026-12", true)]
    [InlineData("decade", false)]
    public void ForecastPeriods_AreValidated(string period, bool valid) =>
        Assert.Equal(valid, new AiForecastRequestValidator().Validate(new AiForecastRequest(period)).IsValid);
}
