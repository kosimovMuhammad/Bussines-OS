using System.Globalization;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Gifs;

// GIPHY API v1: GET /v1/gifs/search and /v1/gifs/trending with api_key, limit, offset, rating.
// Key in user-secrets as GIPHY_API_KEY. The key travels in the query string, so request URLs are never logged.
public class GiphyClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<GiphyClient> logger) : IGifProvider
{
    private const string Base = "https://api.giphy.com/v1/gifs";

    private string? ApiKey => configuration["GIPHY_API_KEY"] is { Length: > 0 } key ? key : null;

    public bool IsConfigured => ApiKey is not null;

    public Task<GifPageDto> SearchAsync(string query, int limit, int offset, CancellationToken cancellationToken = default) =>
        GetAsync($"search?q={Uri.EscapeDataString(query)}", limit, offset, cancellationToken);

    public Task<GifPageDto> TrendingAsync(int limit, int offset, CancellationToken cancellationToken = default) =>
        GetAsync("trending?x=1", limit, offset, cancellationToken);

    private async Task<GifPageDto> GetAsync(string pathAndQuery, int limit, int offset, CancellationToken cancellationToken)
    {
        var key = ApiKey ?? throw new CodedAppException("gifs_not_configured", "GIF search is not configured on this server.", 422);
        var rating = configuration["GIPHY_RATING"] is { Length: > 0 } r ? r : "pg-13";
        var url = $"{Base}/{pathAndQuery}&api_key={Uri.EscapeDataString(key)}&limit={limit}&offset={offset}&rating={Uri.EscapeDataString(rating)}";

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        HttpResponseMessage response;
        string body;
        try
        {
            response = await client.GetAsync(url, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("GIPHY request failed to complete: {Error}", ex.GetType().Name);
            throw new ExternalServiceException("GIF provider timed out or is unreachable") { IsTimeout = true };
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("GIPHY rejected the request: status={Status}", (int)response.StatusCode);
            throw new ExternalServiceException("GIF provider rejected the request")
            {
                ProviderStatusCode = (int)response.StatusCode,
                RetryAfterSeconds = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : null,
            };
        }

        return Parse(body, offset);
    }

    public static GifPageDto Parse(string body, int offset)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var items = new List<GifItemDto>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in data.EnumerateArray())
                {
                    var id = Str(g, "id");
                    if (id is null || !g.TryGetProperty("images", out var images))
                    {
                        continue;
                    }

                    var original = Rendition(images, "original");
                    var preview = Rendition(images, "fixed_width_small") ?? Rendition(images, "fixed_width") ?? original;
                    var gifUrl = Str(original, "url");
                    var mp4 = Str(original, "mp4") ?? Str(Rendition(images, "original_mp4"), "mp4");
                    if (gifUrl is null || mp4 is null)
                    {
                        continue;
                    }

                    items.Add(new GifItemDto(id, Str(preview, "url") ?? gifUrl, gifUrl, mp4, Int(original, "width"), Int(original, "height")));
                }
            }

            int count = 0, total = 0;
            if (doc.RootElement.TryGetProperty("pagination", out var p))
            {
                count = Int(p, "count");
                total = Int(p, "total_count");
            }

            var next = count > 0 && offset + count < total ? (offset + count).ToString(CultureInfo.InvariantCulture) : null;
            return new GifPageDto(items, next);
        }
        catch (JsonException)
        {
            throw new ExternalServiceException("GIF provider returned an unexpected response");
        }
    }

    private static JsonElement? Rendition(JsonElement images, string name) =>
        images.TryGetProperty(name, out var r) && r.ValueKind == JsonValueKind.Object ? r : null;

    private static string? Str(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    // GIPHY sends sizes as strings ("480").
    private static int Int(JsonElement? e, string name)
    {
        if (e is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(name, out var v))
        {
            return 0;
        }

        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
            : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
    }
}
