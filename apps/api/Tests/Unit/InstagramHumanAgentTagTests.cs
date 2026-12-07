using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Infrastructure.Instagram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// After 24 hours Meta rejects a plain message; the send is retried once with the HUMAN_AGENT tag (7 days).
public class InstagramHumanAgentTagTests
{
    private const string OutsideWindow = "{\"error\":{\"message\":\"outside of allowed window\",\"code\":10,\"error_subcode\":2534022}}";
    private const string Ok = "{\"recipient_id\":\"cust\",\"message_id\":\"mid.1\"}";

    private sealed class Scripted(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        private int _next;
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body) = replies[Math.Min(_next++, replies.Length - 1)];
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static InstagramApiClient Make(HttpMessageHandler http) =>
        new(new Factory(http), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), NullLogger<InstagramApiClient>.Instance);

    [Fact]
    public async Task Inside_the_window_the_message_goes_out_without_a_tag()
    {
        var http = new Scripted((HttpStatusCode.OK, Ok));

        var mid = await Make(http).SendMessageAsync("token", "ig-biz", "cust", "salom");

        Assert.Equal("mid.1", mid);
        Assert.Single(http.Bodies);
        Assert.False(JsonDocument.Parse(http.Bodies[0]).RootElement.TryGetProperty("tag", out _));
    }

    [Fact]
    public async Task Outside_the_window_the_message_is_resent_with_the_human_agent_tag()
    {
        var http = new Scripted((HttpStatusCode.BadRequest, OutsideWindow), (HttpStatusCode.OK, Ok));

        var mid = await Make(http).SendMessageAsync("token", "ig-biz", "cust", "salom");

        Assert.Equal("mid.1", mid);
        Assert.Equal(2, http.Bodies.Count);
        var retry = JsonDocument.Parse(http.Bodies[1]).RootElement;
        Assert.Equal("HUMAN_AGENT", retry.GetProperty("tag").GetString());
        Assert.Equal("MESSAGE_TAG", retry.GetProperty("messaging_type").GetString());
        Assert.Equal("salom", retry.GetProperty("message").GetProperty("text").GetString());
        Assert.Equal("cust", retry.GetProperty("recipient").GetProperty("id").GetString());
    }

    [Fact]
    public async Task When_the_tag_is_rejected_too_the_outside_window_error_is_returned()
    {
        var http = new Scripted((HttpStatusCode.BadRequest, OutsideWindow), (HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"no permission\",\"code\":3}}"));

        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => Make(http).SendAttachmentAsync("token", "ig-biz", "cust", "image", "https://files.test/a.jpg", null));

        Assert.Equal("10", ex.ProviderErrorCode);
        Assert.Equal(2, http.Bodies.Count);
    }

    [Fact]
    public async Task Other_errors_are_not_retried()
    {
        var http = new Scripted((HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"bad token\",\"code\":190}}"));

        await Assert.ThrowsAsync<ExternalServiceException>(() => Make(http).SendMessageAsync("token", "ig-biz", "cust", "salom"));

        Assert.Single(http.Bodies);
    }
}
