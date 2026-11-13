using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Regression: Gemini 3.x spent ~95% of maxOutputTokens "thinking" (488 of 512 on a reply-suggestion call), so the JSON
// answer was cut off (finishReason MAX_TOKENS) and every AI feature failed or showed a fragment.
public class GeminiClientTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public string? LastBody { get; private set; }
        public string? LastUrl { get; private set; }
        public string Response { get; set; } = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri!.ToString();
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (GeminiClient Client, Capture Http) Build(string? model = null)
    {
        var http = new Capture();
        var settings = new Dictionary<string, string?> { ["GEMINI_API_KEY"] = "test-key", ["GEMINI_MODEL"] = model };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return (new GeminiClient(new Factory(http), config, NullLogger<GeminiClient>.Instance), http);
    }

    [Fact]
    public async Task Gemini3_IsAskedForMinimalThinking_SoTheWholeBudgetGoesToTheAnswer()
    {
        var (client, http) = Build();

        await client.GenerateAsync("hi", jsonMode: true, maxOutputTokens: 512);

        using var body = JsonDocument.Parse(http.LastBody!);
        var config = body.RootElement.GetProperty("generationConfig");
        Assert.Equal("minimal", config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        Assert.Equal(512, config.GetProperty("maxOutputTokens").GetInt32());
        Assert.Contains($"/models/{GeminiClient.DefaultModel}:generateContent", http.LastUrl);
    }

    [Fact]
    public async Task Gemini25Flash_GetsAZeroThinkingBudget_AndTheModelComesFromConfiguration()
    {
        var (client, http) = Build("gemini-2.5-flash");

        await client.GenerateAsync("hi");

        using var body = JsonDocument.Parse(http.LastBody!);
        Assert.Equal(0, body.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32());
        Assert.Contains("/models/gemini-2.5-flash:generateContent", http.LastUrl);
    }

    [Fact]
    public async Task ACutOffAnswer_IsNeverReturnedAsIfComplete()
    {
        var (client, http) = Build();
        http.Response = """{"candidates":[{"finishReason":"MAX_TOKENS","content":{"parts":[{"text":"{\"suggestions\": [\"Здравствуйте"}]}}]}""";

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GenerateAsync("hi", jsonMode: true, maxOutputTokens: 512));
    }

    private sealed class Sequence(params (HttpStatusCode Status, string Body)[] answers) : HttpMessageHandler
    {
        private int next;
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsolutePath);
            var (status, body) = answers[Math.Min(next++, answers.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static GeminiClient WithSequence(Sequence http) =>
        new(new Factory(http), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GEMINI_API_KEY"] = "k" }).Build(),
            NullLogger<GeminiClient>.Instance) { RetryDelay = TimeSpan.Zero };

    private const string Busy = """{"error":{"code":503,"message":"This model is currently experiencing high demand.","status":"UNAVAILABLE"}}""";
    private const string Ok = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"done"}]}}]}""";

    [Fact]
    public async Task ABusyModel_IsRetried_ThenTheFallbackModelAnswers()
    {
        var http = new Sequence((HttpStatusCode.ServiceUnavailable, Busy), (HttpStatusCode.ServiceUnavailable, Busy), (HttpStatusCode.OK, Ok));

        Assert.Equal("done", await WithSequence(http).GenerateAsync("hi"));
        Assert.Equal(
            [$"/v1beta/models/{GeminiClient.DefaultModel}:generateContent", $"/v1beta/models/{GeminiClient.DefaultModel}:generateContent", $"/v1beta/models/{GeminiClient.DefaultFallbackModel}:generateContent"],
            http.Urls);
    }

    [Fact]
    public async Task WhenEverythingIsBusy_TheCallerGetsServiceUnavailable_AfterThreeTries()
    {
        var http = new Sequence((HttpStatusCode.ServiceUnavailable, Busy));

        await Assert.ThrowsAsync<BusinessOS.Application.Configurations.Exceptions.ServiceUnavailableException>(() => WithSequence(http).GenerateAsync("hi"));
        Assert.Equal(3, http.Urls.Count);
    }

    [Fact]
    public async Task AQuotaError_IsNotRetried()
    {
        var http = new Sequence((HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"quota"}}"""));

        await Assert.ThrowsAsync<BusinessOS.Application.Configurations.Exceptions.RateLimitedException>(() => WithSequence(http).GenerateAsync("hi"));
        Assert.Single(http.Urls);
    }

    [Fact]
    public void OnlyKnownModelFamilies_GetAThinkingSetting()
    {
        Assert.Null(GeminiClient.ThinkingConfig("gemini-flash-latest")); // rejects thinkingLevel "minimal" with a 400
        Assert.NotNull(GeminiClient.ThinkingConfig("gemini-3.5-flash"));
    }

    [Fact]
    public async Task ThoughtParts_AreLeftOut_AndSplitAnswersAreJoined()
    {
        var (client, http) = Build();
        http.Response = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"thinking...","thought":true},{"text":"Hello, "},{"text":"world"}]}}]}""";

        Assert.Equal("Hello, world", await client.GenerateAsync("hi"));
    }
}
