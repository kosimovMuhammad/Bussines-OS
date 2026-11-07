using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Ai;

public partial class GeminiClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<GeminiClient> logger) : IGeminiClient
{
    private const string Model = "gemini-3.6-flash";

    public async Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
    {
        var apiKey = configuration["GEMINI_API_KEY"];
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException("GEMINI_API_KEY is not configured");
        }

        var client = httpClientFactory.CreateClient();
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync(
            $"https://generativelanguage.googleapis.com/v1beta/models/{Model}:generateContent?key={apiKey}",
            new
            {
                contents = new[] { new { parts = new[] { new { text = prompt } } } },
                generationConfig = new
                {
                    maxOutputTokens,
                    responseMimeType = jsonMode ? "application/json" : "text/plain",
                },
            },
            cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Gemini request failed");
            throw new ServiceUnavailableException("The AI service is not available right now, try again later");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Gemini request timed out");
            throw new ServiceUnavailableException("The AI service timed out, try again later");
        }

        var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);
        logger.LogDebug("Gemini raw response ({StatusCode}): {Body}", (int)response.StatusCode, rawBody);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (status == 429)
            {
                // Free tier: 20 requests/day. Classified as a 429 with the wait time, not an unhandled exception.
                var retryAfter = RetryAfterSeconds(response, rawBody);
                logger.LogWarning("Gemini rate limit / quota exhausted (429); retry after {RetryAfterSeconds}s", retryAfter);
                throw new RateLimitedException("The AI service is rate limited (quota exhausted), try again later", retryAfter);
            }

            // The raw body is only logged at debug level above; callers get a sanitized message. A rejected key or an
            // upstream outage is not the caller's fault (and must not look like "log in again"): 503.
            if (status is 401 or 403 or >= 500)
            {
                logger.LogError("Gemini API answered {StatusCode} (check GEMINI_API_KEY / upstream status)", status);
                throw new ServiceUnavailableException("The AI service is not available right now, try again later");
            }

            throw new ExternalServiceException($"Gemini API error: {status}") { ProviderStatusCode = status };
        }

        var body = JsonSerializer.Deserialize<JsonElement>(rawBody);

        if (!body.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
        {
            var blockReason = body.TryGetProperty("promptFeedback", out var feedback) && feedback.TryGetProperty("blockReason", out var reason)
                ? reason.GetString()
                : "no candidates returned";
            throw new InvalidOperationException($"Gemini returned no usable response (reason: {blockReason})");
        }

        var candidate = candidates[0];
        var finishReason = candidate.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;
        if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts) || parts.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"Gemini returned no content (finishReason: {finishReason ?? "unknown"})");
        }

        return parts[0].GetProperty("text").GetString() ?? string.Empty;
    }

    // Seconds to wait: Retry-After header, else Gemini's RetryInfo detail ("retryDelay": "13s") or the "retry in 13.2s" hint in the
    // message, else - for a daily quota - until the quota resets (midnight Pacific, approximated as 08:00 UTC), else 60.
    internal static int RetryAfterSeconds(HttpResponseMessage response, string body, DateTime? utcNow = null)
    {
        if (response.Headers.RetryAfter is { } header)
        {
            var seconds = header.Delta?.TotalSeconds ?? (header.Date.HasValue ? (header.Date.Value - DateTimeOffset.UtcNow).TotalSeconds : 0);
            if (seconds > 0)
            {
                return (int)Math.Ceiling(seconds);
            }
        }

        var match = RetryDelayPattern().Match(body);
        if (match.Success && double.TryParse(match.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            return (int)Math.Ceiling(parsed);
        }

        if (body.Contains("PerDay", StringComparison.OrdinalIgnoreCase))
        {
            var now = utcNow ?? DateTime.UtcNow;
            var reset = now.Date.AddHours(8);
            if (reset <= now)
            {
                reset = reset.AddDays(1);
            }

            return (int)Math.Ceiling((reset - now).TotalSeconds);
        }

        return 60;
    }

    [GeneratedRegex(@"(?:""retryDelay""\s*:\s*""|retry in\s+)(?<s>\d+(?:\.\d+)?)s", RegexOptions.IgnoreCase)]
    private static partial Regex RetryDelayPattern();
}
