using BusinessOS.Application.Abstraction;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Files;

public class RemoteImageDownloader(IHttpClientFactory httpClientFactory, ILogger<RemoteImageDownloader> logger) : IRemoteImageDownloader
{
    public Task<(byte[] Content, string MimeType)?> DownloadAsync(string url, long maxBytes, CancellationToken cancellationToken = default) =>
        FetchAsync(url, maxBytes, imagesOnly: true, cancellationToken);

    public Task<(byte[] Content, string MimeType)?> DownloadFileAsync(string url, long maxBytes, CancellationToken cancellationToken = default) =>
        FetchAsync(url, maxBytes, imagesOnly: false, cancellationToken);

    private async Task<(byte[] Content, string MimeType)?> FetchAsync(string url, long maxBytes, bool imagesOnly, CancellationToken cancellationToken)
    {
        // Only public https URLs from the provider; never follow a scheme/host an attacker-controlled field could name.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var mime = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes
                || (imagesOnly && (mime is null || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))))
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return bytes.LongLength > maxBytes ? null : (bytes, mime ?? "application/octet-stream");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The URL is a signed CDN link - log only the host.
            logger.LogWarning(ex, "Avatar download from {Host} failed", uri.Host);
            return null;
        }
    }
}
