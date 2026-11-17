using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Ai;

// Groq (OpenAI-compatible chat completions): very fast answers for chat-style features. GROQ_API_KEY turns it on,
// GROQ_MODEL overrides the model.
public class GroqClient(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<GroqClient> logger) : IGeminiClient
{
    // Must be in the account's model list (GET /openai/v1/models); Llama 3.3 70B is not offered to every account.
    public const string DefaultModel = "openai/gpt-oss-120b";
    public const string Endpoint = "https://api.groq.com/openai/v1/chat/completions";

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(configuration["GROQ_API_KEY"]);

    private string Model => string.IsNullOrWhiteSpace(configuration["GROQ_MODEL"]) ? DefaultModel : configuration["GROQ_MODEL"]!.Trim();

    public async Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
    {
        var apiKey = configuration["GROQ_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("GROQ_API_KEY is not configured");
        }

        HttpResponseMessage? response = null;
        var raw = string.Empty;
        // One retry for a momentary 5xx / network error / timeout; quota and bad requests are not retried.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }

            try
            {
                response = await SendAsync(apiKey.Trim(), prompt, jsonMode, maxOutputTokens, cancellationToken);
                raw = await response.Content.ReadAsStringAsync(cancellationToken);
                if ((int)response.StatusCode < 500)
                {
                    break;
                }
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Groq request failed");
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Groq request timed out");
            }

            if (attempt == 1)
            {
                throw new ServiceUnavailableException("The AI service is busy right now, try again in a minute");
            }
        }

        var status = (int)response!.StatusCode;
        if (status == 429)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta is { } delta ? (int)Math.Ceiling(delta.TotalSeconds) : 60;
            logger.LogWarning("Groq rate limit reached (429); retry after {RetryAfterSeconds}s", retryAfter);
            throw new RateLimitedException("The AI service is rate limited, try again later", Math.Max(1, retryAfter));
        }

        if (!response.IsSuccessStatusCode)
        {
            logger.LogDebug("Groq error body ({StatusCode}): {Body}", status, raw);
            if (status is 401 or 403 or >= 500)
            {
                logger.LogError("Groq API answered {StatusCode} (check GROQ_API_KEY / GROQ_MODEL)", status);
                throw new ServiceUnavailableException("The AI service is not available right now, try again later");
            }

            throw new ExternalServiceException($"Groq API error: {status}") { ProviderStatusCode = status };
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.TryGetProperty("usage", out var usage) && usage.TryGetProperty("total_tokens", out var total) && total.TryGetInt32(out var tokens))
        {
            AiTokenMeter.Add(tokens);
        }

        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("Groq returned no choices");
        }

        var choice = choices[0];
        var finish = choice.TryGetProperty("finish_reason", out var fr) ? fr.GetString() : null;
        if (finish == "length")
        {
            // A cut-off answer is never shown as complete (same rule as for Gemini).
            throw new InvalidOperationException("Groq answer was cut off (finish_reason: length)");
        }

        var content = choice.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var c) ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException($"Groq returned an empty answer (finish_reason: {finish ?? "unknown"})");
        }

        return content;
    }

    private Task<HttpResponseMessage> SendAsync(string apiKey, string prompt, bool jsonMode, int maxOutputTokens, CancellationToken ct)
    {
        var messages = new List<object>();
        if (jsonMode)
        {
            // JSON mode requires the word "JSON" in the conversation.
            messages.Add(new { role = "system", content = "Answer with one valid JSON object only, no prose or code fences." });
        }

        messages.Add(new { role = "user", content = prompt });

        var body = new Dictionary<string, object>
        {
            ["model"] = Model,
            ["messages"] = messages,
            ["max_completion_tokens"] = maxOutputTokens,
            ["temperature"] = 0.4,
        };
        // gpt-oss models reason before answering and the reasoning counts against max_completion_tokens; our tasks
        // are short and well-specified, so a low effort keeps answers fast and complete.
        if (Model.StartsWith("openai/gpt-oss", StringComparison.OrdinalIgnoreCase))
        {
            body["reasoning_effort"] = "low";
        }

        if (jsonMode)
        {
            body["response_format"] = new { type = "json_object" };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return httpClientFactory.CreateClient().SendAsync(request, ct);
    }
}

// Picks the AI provider for every feature: AI_PROVIDER = groq | gemini (default: groq when GROQ_API_KEY is set).
// When the chosen provider fails (busy, quota, outage, cut-off answer) and the other one is configured, the same
// request is retried there, so one provider's bad minute does not break the AI features.
public class RoutingAiClient(GroqClient groq, GeminiClient gemini, IConfiguration configuration, ILogger<RoutingAiClient> logger) : IGeminiClient
{
    private bool GeminiConfigured => !string.IsNullOrWhiteSpace(configuration["GEMINI_API_KEY"]);

    internal (IGeminiClient Primary, IGeminiClient? Secondary, string PrimaryName) Order()
    {
        var setting = configuration["AI_PROVIDER"]?.Trim().ToLowerInvariant();
        var groqFirst = setting switch
        {
            "groq" => true,
            "gemini" => false,
            _ => groq.IsConfigured,
        };

        return groqFirst
            ? (groq, GeminiConfigured ? gemini : null, "Groq")
            : (gemini, groq.IsConfigured ? groq : null, "Gemini");
    }

    public async Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default)
    {
        var (primary, secondary, name) = Order();
        if (secondary is null)
        {
            return await primary.GenerateAsync(prompt, jsonMode, maxOutputTokens, cancellationToken);
        }

        try
        {
            return await primary.GenerateAsync(prompt, jsonMode, maxOutputTokens, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("{Provider} failed ({Error}); answering with the other AI provider", name, ex.GetType().Name);
            return await secondary.GenerateAsync(prompt, jsonMode, maxOutputTokens, cancellationToken);
        }
    }
}
