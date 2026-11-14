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
    public const string DefaultModel = "gemini-3.6-flash";
    public const string DefaultFallbackModel = "gemini-3.5-flash";

    // GEMINI_MODEL / GEMINI_FALLBACK_MODEL override the models without a code change.
    private string Model => Setting("GEMINI_MODEL", DefaultModel);
    private string FallbackModel => Setting("GEMINI_FALLBACK_MODEL", DefaultFallbackModel);

    // Pause before retrying an overloaded model (tests set it to zero).
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1.5);

    private string Setting(string key, string fallback) =>
        string.IsNullOrWhiteSpace(configuration[key]) ? fallback : configuration[key]!.Trim();

    // Gemini 2.5+/3.x "think" before answering and the thoughts are billed against maxOutputTokens. Every call here is
    // a short, well-specified task (reply suggestions, a summary, a classification), and with the default thinking the
    // model spent ~95% of a 256-token budget thinking and returned a cut-off fragment (finishReason MAX_TOKENS).
    // Minimal thinking leaves the whole budget for the answer. Only the families known to accept these settings get them
    // (e.g. gemini-flash-latest rejects thinkingLevel "minimal" with a 400).
    internal static object? ThinkingConfig(string model)
    {
        if (model.StartsWith("gemini-2.5", StringComparison.OrdinalIgnoreCase))
        {
            return new { thinkingBudget = model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? 128 : 0 };
        }

        return model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase) ? new { thinkingLevel = "minimal" } : null;
    }

    public async Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
    {
        var apiKey = configuration["GEMINI_API_KEY"];
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException("GEMINI_API_KEY is not configured");
        }

        // A busy model (503 "experiencing high demand") or a 5xx/timeout is usually momentary: try the same model once
        // more after a short pause, then the fallback model. Anything else (quota, bad key, bad request) is not retried.
        var primary = Model;
        var attempts = new List<string> { primary, primary };
        if (!string.Equals(FallbackModel, primary, StringComparison.OrdinalIgnoreCase))
        {
            attempts.Add(FallbackModel);
        }

        var model = primary;
        HttpResponseMessage? response = null;
        var rawBody = string.Empty;
        for (var i = 0; i < attempts.Count; i++)
        {
            model = attempts[i];
            if (i > 0)
            {
                logger.LogWarning("Gemini attempt {Attempt} with model {Model} after a transient failure", i + 1, model);
                await Task.Delay(RetryDelay, cancellationToken);
            }

            var transient = false;
            try
            {
                response = await SendAsync(apiKey, model, prompt, jsonMode, maxOutputTokens, cancellationToken);
                rawBody = await response.Content.ReadAsStringAsync(cancellationToken);
                transient = (int)response.StatusCode >= 500;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Gemini request failed");
                transient = true;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Gemini request timed out");
                transient = true;
            }

            if (!transient)
            {
                break;
            }

            if (i == attempts.Count - 1)
            {
                throw new ServiceUnavailableException("The AI service is busy right now, try again in a minute");
            }
        }

        logger.LogDebug("Gemini raw response ({StatusCode}): {Body}", (int)response!.StatusCode, rawBody);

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
        if (body.TryGetProperty("usageMetadata", out var usage) && usage.TryGetProperty("totalTokenCount", out var total) && total.TryGetInt32(out var tokens))
        {
            AiTokenMeter.Add(tokens);
        }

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

        // The answer can be split over several parts; thought summaries (thought: true) are never part of it.
        var text = string.Concat(parts.EnumerateArray()
            .Where(p => !(p.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
            .Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : null));

        if (finishReason == "MAX_TOKENS")
        {
            // A cut-off answer must never be shown as if it were complete: JSON would not parse anyway, and a truncated
            // sentence is worse than an honest "try again".
            logger.LogWarning("Gemini hit maxOutputTokens={Max} (model {Model}, json={Json}); answer discarded", maxOutputTokens, model, jsonMode);
            throw new InvalidOperationException("Gemini answer was cut off (finishReason: MAX_TOKENS)");
        }

        return text;
    }

    private Task<HttpResponseMessage> SendAsync(string apiKey, string model, string prompt, bool jsonMode, int maxOutputTokens, CancellationToken cancellationToken)
    {
        var generationConfig = new Dictionary<string, object>
        {
            ["maxOutputTokens"] = maxOutputTokens,
            ["responseMimeType"] = jsonMode ? "application/json" : "text/plain",
        };
        if (ThinkingConfig(model) is { } thinking)
        {
            generationConfig["thinkingConfig"] = thinking;
        }

        return httpClientFactory.CreateClient().PostAsJsonAsync(
            $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}",
            new
            {
                contents = new[] { new { parts = new[] { new { text = prompt } } } },
                generationConfig,
            },
            cancellationToken);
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
