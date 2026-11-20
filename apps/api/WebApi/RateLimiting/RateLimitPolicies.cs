using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace BusinessOS.WebApi.RateLimiting;

// Named rate-limit policies. Apply with [EnableRateLimiting(RateLimitPolicies.X)].
//
//   auth      login / register / refresh ...: per client IP, 5 per minute (it used to be ONE counter shared by every
//             user, so five logins from anywhere locked everybody out).
//   webhooks  unauthenticated provider callbacks (WhatsApp, Instagram, Telegram, SMS, payments, Google
//             Calendar): per client IP. Generous, because Meta/Telegram legitimately burst and a 429 makes
//             them retry later; the point is to stop a flood of forged requests from burning CPU on signature
//             checks and filling the outbox, not to throttle real traffic.
//   ai        every /ai/* call: per signed-in user, since each call spends money with the AI provider.
//   forms     public website forms (view + submit): per client IP, 20 per minute - enough for a real visitor,
//             not for a script filling the CRM with junk leads.
//
// Limits are fixed one-minute windows, configurable: RATE_LIMIT_WEBHOOKS_PER_MINUTE (default 600) and
// RATE_LIMIT_AI_PER_MINUTE (default 30 per user) and RATE_LIMIT_AUTH_PER_MINUTE (default 5 per IP); 0 or less disables
// that policy.
public static class RateLimitPolicies
{
    public const string Auth = "auth";
    public const string Webhooks = "webhooks";
    public const string Ai = "ai";
    public const string Forms = "forms";

    public const int DefaultAuthPerMinute = 5;
    public const int DefaultWebhooksPerMinute = 600;
    public const int DefaultAiPerMinute = 30;
    public const int DefaultFormsPerMinute = 20;

    public static void Configure(RateLimiterOptions options, IConfiguration configuration)
    {
        var authPerMinute = configuration.GetValue("RATE_LIMIT_AUTH_PER_MINUTE", DefaultAuthPerMinute);
        var webhooksPerMinute = configuration.GetValue("RATE_LIMIT_WEBHOOKS_PER_MINUTE", DefaultWebhooksPerMinute);
        var aiPerMinute = configuration.GetValue("RATE_LIMIT_AI_PER_MINUTE", DefaultAiPerMinute);
        var formsPerMinute = configuration.GetValue("RATE_LIMIT_FORMS_PER_MINUTE", DefaultFormsPerMinute);

        options.AddPolicy(Auth, context => AuthPartition(context, authPerMinute));
        options.AddPolicy(Webhooks, context => WebhookPartition(context, webhooksPerMinute));
        options.AddPolicy(Ai, context => AiPartition(context, aiPerMinute));
        options.AddPolicy(Forms, context => Window($"forms:{ClientIp(context)}", formsPerMinute));

        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = WriteRejectionAsync;
    }

    public static RateLimitPartition<string> AuthPartition(HttpContext context, int permitsPerMinute) =>
        Window($"auth:{ClientIp(context)}", permitsPerMinute);

    public static RateLimitPartition<string> WebhookPartition(HttpContext context, int permitsPerMinute) =>
        Window($"webhook:{ClientIp(context)}", permitsPerMinute);

    public static RateLimitPartition<string> AiPartition(HttpContext context, int permitsPerMinute)
    {
        // Needs UseAuthentication() to have run first (see Program.cs). An anonymous caller never reaches
        // a real /ai action (it would be a 401), but is still bucketed by IP so the limiter cannot be dodged.
        var userId = context.User.FindFirst("sub")?.Value;
        return Window(userId is not null ? $"ai:user:{userId}" : $"ai:ip:{ClientIp(context)}", permitsPerMinute);
    }

    // Same error envelope as every other API error, plus retryAfter like the AI quota 429.
    public static async ValueTask WriteRejectionAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var response = rejected.HttpContext.Response;
        response.StatusCode = StatusCodes.Status429TooManyRequests;

        int? retryAfter = rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : null;
        if (retryAfter is not null)
        {
            response.Headers.RetryAfter = retryAfter.Value.ToString();
        }

        await response.WriteAsJsonAsync(
            new { statusCode = 429, message = "Too many requests. Please slow down and try again shortly.", error = "Too Many Requests", retryAfter },
            cancellationToken);
    }

    private static RateLimitPartition<string> Window(string key, int permitsPerMinute) =>
        permitsPerMinute <= 0
            ? RateLimitPartition.GetNoLimiter(key)
            : RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    // Behind a reverse proxy this is the proxy's address unless forwarded headers are trusted
    // (TRUST_FORWARDED_HEADERS=true, see Program.cs); otherwise every client would share one bucket.
    private static string ClientIp(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
