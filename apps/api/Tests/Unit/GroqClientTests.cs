using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Infrastructure.Ai;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Groq as the fast AI provider, Gemini as the fallback (and the other way round with AI_PROVIDER=gemini).
public class GroqClientTests
{
    private sealed class Scripted : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json(HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return Respond(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string GroqOk = """{"choices":[{"finish_reason":"stop","message":{"content":"from groq"}}],"usage":{"total_tokens":42}}""";
    private const string GeminiOk = """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"from gemini"}]}}]}""";

    private static (RoutingAiClient Router, GroqClient Groq, Scripted Http) Build(Dictionary<string, string?> settings)
    {
        var http = new Scripted();
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var factory = new Factory(http);
        var groq = new GroqClient(factory, config, NullLogger<GroqClient>.Instance) { RetryDelay = TimeSpan.Zero };
        var gemini = new GeminiClient(factory, config, NullLogger<GeminiClient>.Instance) { RetryDelay = TimeSpan.Zero };
        return (new RoutingAiClient(groq, gemini, config, NullLogger<RoutingAiClient>.Instance), groq, http);
    }

    [Fact]
    public async Task Groq_SendsAnOpenAiStyleRequest_WithJsonMode_AndCountsTokens()
    {
        var (_, groq, http) = Build(new() { ["GROQ_API_KEY"] = "gsk_test" });
        http.Respond = _ => Json(HttpStatusCode.OK, GroqOk);

        using var meter = AiTokenMeter.Begin();
        var answer = await groq.GenerateAsync("Give JSON", jsonMode: true, maxOutputTokens: 300);

        Assert.Equal("from groq", answer);
        Assert.Equal(42, meter.Total);
        var request = http.Requests.Single();
        Assert.Equal(GroqClient.Endpoint, request.RequestUri!.ToString());
        Assert.Equal(("Bearer", "gsk_test"), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
        using var body = JsonDocument.Parse(http.Bodies.Single());
        Assert.Equal(GroqClient.DefaultModel, body.RootElement.GetProperty("model").GetString());
        Assert.Equal(300, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("system", body.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("low", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Groq_CutOffAnswer_IsRejected_And429_IsARateLimit()
    {
        var (_, groq, http) = Build(new() { ["GROQ_API_KEY"] = "k" });
        http.Respond = _ => Json(HttpStatusCode.OK, """{"choices":[{"finish_reason":"length","message":{"content":"half"}}]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => groq.GenerateAsync("x"));

        http.Respond = _ => Json(HttpStatusCode.TooManyRequests, "{}");
        var ex = await Assert.ThrowsAsync<RateLimitedException>(() => groq.GenerateAsync("x"));
        Assert.Equal(60, ex.RetryAfterSeconds);
    }

    [Fact]
    public async Task Router_UsesGroqFirst_AndFallsBackToGemini_WhenGroqIsBusy()
    {
        var (router, _, http) = Build(new() { ["GROQ_API_KEY"] = "k", ["GEMINI_API_KEY"] = "g" });
        http.Respond = r => r.RequestUri!.Host.Contains("groq") ? Json(HttpStatusCode.TooManyRequests, "{}") : Json(HttpStatusCode.OK, GeminiOk);

        Assert.Equal("from gemini", await router.GenerateAsync("hi"));
        Assert.Contains(http.Requests, r => r.RequestUri!.Host.Contains("groq"));
        Assert.Contains(http.Requests, r => r.RequestUri!.Host.Contains("googleapis"));
    }

    [Fact]
    public async Task Router_ProviderSetting_And_SingleProvider_Behave()
    {
        var (geminiFirst, _, http) = Build(new() { ["GROQ_API_KEY"] = "k", ["GEMINI_API_KEY"] = "g", ["AI_PROVIDER"] = "gemini" });
        http.Respond = r => r.RequestUri!.Host.Contains("groq") ? Json(HttpStatusCode.OK, GroqOk) : Json(HttpStatusCode.OK, GeminiOk);
        Assert.Equal("from gemini", await geminiFirst.GenerateAsync("hi"));

        // Only Gemini configured: exactly the old behaviour, errors are not swallowed.
        var (onlyGemini, _, http2) = Build(new() { ["GEMINI_API_KEY"] = "g" });
        http2.Respond = _ => Json(HttpStatusCode.TooManyRequests, "{}");
        await Assert.ThrowsAsync<RateLimitedException>(() => onlyGemini.GenerateAsync("hi"));
        Assert.DoesNotContain(http2.Requests, r => r.RequestUri!.Host.Contains("groq"));
    }
}
