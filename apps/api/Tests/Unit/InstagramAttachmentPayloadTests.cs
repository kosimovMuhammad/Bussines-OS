using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Infrastructure.Instagram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Regression: every photo sent to Instagram failed with 400 "message[attachments][0] must be a valid json
// object" - "attachments" went out as a single object instead of an array.
public class InstagramAttachmentPayloadTests
{
    private sealed class Capturing : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"recipient_id\":\"cust\",\"message_id\":\"mid.1\"}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (InstagramApiClient Client, Capturing Http) Make()
    {
        var http = new Capturing();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        return (new InstagramApiClient(new Factory(http), config, NullLogger<InstagramApiClient>.Instance), http);
    }

    [Fact]
    public async Task An_image_goes_out_as_an_attachments_array()
    {
        var (client, http) = Make();

        var mid = await client.SendAttachmentAsync("token", "ig-biz", "cust", "image", "https://files.test/a.jpg", null);

        Assert.Equal("mid.1", mid);
        using var doc = JsonDocument.Parse(http.Body!);
        var attachments = doc.RootElement.GetProperty("message").GetProperty("attachments");
        Assert.Equal(JsonValueKind.Array, attachments.ValueKind);
        Assert.Equal("image", attachments[0].GetProperty("type").GetString());
        Assert.Equal("https://files.test/a.jpg", attachments[0].GetProperty("payload").GetProperty("url").GetString());
    }

    [Fact]
    public async Task Other_files_go_out_as_a_single_attachment()
    {
        var (client, http) = Make();

        await client.SendAttachmentAsync("token", "ig-biz", "cust", "video", "https://files.test/v.mp4", "mid.0");

        using var doc = JsonDocument.Parse(http.Body!);
        var message = doc.RootElement.GetProperty("message");
        Assert.Equal(JsonValueKind.Object, message.GetProperty("attachment").ValueKind);
        Assert.Equal("mid.0", doc.RootElement.GetProperty("reply_to").GetProperty("mid").GetString());
    }
}
