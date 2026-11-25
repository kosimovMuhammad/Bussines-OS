using BusinessOS.Application.Abstraction;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Files;

public class RemoteImageDownloader(IHttpClientFactory httpClientFactory, ILogger<RemoteImageDownloader> logger) : IRemoteImageDownloader
{
    // Meta's CDN (lookaside.fbsbx.com, the Instagram attachment links) answers a request without a browser
    // User-Agent with an HTML "log in / checkpoint" page and status 200 instead of the file.
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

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
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "image/*,video/*,audio/*,application/pdf,*/*;q=0.8");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var headerMime = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes)
            {
                logger.LogWarning("Media download from {Host} failed: status={Status}", uri.Host, (int)response.StatusCode);
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.LongLength > maxBytes || bytes.Length == 0)
            {
                return null;
            }

            // Trust the bytes over the header: a web page is never a customer's file.
            var mime = Sniff(bytes) ?? headerMime ?? "application/octet-stream";
            if (LooksLikeHtml(bytes) || mime.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Media download from {Host} returned a web page instead of a file", uri.Host);
                return null;
            }

            if (imagesOnly && !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return (bytes, mime);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The URL is a signed CDN link - log only the host.
            logger.LogWarning(ex, "Media download from {Host} failed", uri.Host);
            return null;
        }
    }

    // The type from the file's first bytes, for the formats customers send; null when unknown.
    internal static string? Sniff(byte[] b)
    {
        bool At(int offset, params byte[] sig) => b.Length >= offset + sig.Length && sig.Select((x, i) => b[offset + i] == x).All(ok => ok);

        if (At(0, 0xFF, 0xD8, 0xFF)) return "image/jpeg";
        if (At(0, 0x89, 0x50, 0x4E, 0x47)) return "image/png";
        if (At(0, 0x47, 0x49, 0x46, 0x38)) return "image/gif";
        if (At(0, 0x52, 0x49, 0x46, 0x46) && At(8, 0x57, 0x45, 0x42, 0x50)) return "image/webp";
        if (At(0, 0x52, 0x49, 0x46, 0x46) && At(8, 0x57, 0x41, 0x56, 0x45)) return "audio/wav";
        if (At(0, 0x25, 0x50, 0x44, 0x46)) return "application/pdf";
        if (At(0, 0x4F, 0x67, 0x67, 0x53)) return "audio/ogg";
        if (At(0, 0x1A, 0x45, 0xDF, 0xA3)) return "video/webm";
        if (At(0, 0x49, 0x44, 0x33) || At(0, 0xFF, 0xFB)) return "audio/mpeg";
        if (At(4, 0x66, 0x74, 0x79, 0x70))
        {
            // ISO media: M4A for audio brands, MP4 otherwise
            var brand = System.Text.Encoding.ASCII.GetString(b, 8, Math.Min(4, b.Length - 8));
            return brand.StartsWith("M4A", StringComparison.Ordinal) ? "audio/mp4" : "video/mp4";
        }

        return null;
    }

    private static bool LooksLikeHtml(byte[] b)
    {
        var head = System.Text.Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 256)).TrimStart('﻿', ' ', '\r', '\n', '\t');
        return head.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }
}
