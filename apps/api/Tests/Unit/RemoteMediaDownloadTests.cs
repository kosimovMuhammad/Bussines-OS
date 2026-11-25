using System.Net;
using BusinessOS.Infrastructure.Files;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Regression: a photo a customer sent on Instagram showed "File unavailable" - Meta's CDN answered the
// header-less request with an HTML log-in page (status 200), which was stored as the "image".
public class RemoteMediaDownloadTests
{
    private sealed class Stub(byte[] body, string contentType) : HttpMessageHandler
    {
        public string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            UserAgent = request.Headers.UserAgent.ToString();
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46];

    [Fact]
    public async Task A_web_page_is_not_taken_for_the_customers_file()
    {
        var html = System.Text.Encoding.UTF8.GetBytes("<!DOCTYPE html><html><title>Log in</title></html>");
        var downloader = new RemoteImageDownloader(new Factory(new Stub(html, "text/html")), NullLogger<RemoteImageDownloader>.Instance);

        Assert.Null(await downloader.DownloadFileAsync("https://lookaside.fbsbx.com/ig_messaging_cdn/?asset_id=1", 1024));
    }

    [Fact]
    public async Task Sends_a_browser_user_agent_and_trusts_the_bytes_over_a_generic_header()
    {
        var stub = new Stub(Jpeg, "application/octet-stream");
        var downloader = new RemoteImageDownloader(new Factory(stub), NullLogger<RemoteImageDownloader>.Instance);

        var file = await downloader.DownloadFileAsync("https://lookaside.fbsbx.com/ig_messaging_cdn/?asset_id=1", 1024);

        Assert.NotNull(file);
        Assert.Equal("image/jpeg", file.Value.MimeType);
        Assert.Contains("Mozilla/5.0", stub.UserAgent);
    }

    [Theory]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D }, "application/pdf")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D }, "image/png")]
    [InlineData(new byte[] { 0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x4D, 0x34, 0x41, 0x20 }, "audio/mp4")]
    [InlineData(new byte[] { 0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D }, "video/mp4")]
    public void Sniffs_the_formats_customers_send(byte[] head, string mime) =>
        Assert.Equal(mime, RemoteImageDownloader.Sniff(head));
}
