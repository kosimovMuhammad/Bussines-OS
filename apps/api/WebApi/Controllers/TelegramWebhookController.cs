using Microsoft.AspNetCore.RateLimiting;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("webhooks/telegram")]
[AllowAnonymous]
[EnableRateLimiting(BusinessOS.WebApi.RateLimiting.RateLimitPolicies.Webhooks)]
public class TelegramWebhookController(IInboundWebhookInbox inbox) : ControllerBase
{
    [HttpPost("{secret}")]
    [RequestSizeLimit(BusinessOS.WebApi.Webhooks.WebhookSecurity.MaxWebhookBodyBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Receive(string secret, CancellationToken ct)
    {
        // Telegram echoes the secret_token we registered via setWebhook back on every call in
        // this header - it must match the {secret} segment in the URL we gave Telegram
        // (TelegramService.ConnectAccountAsync sets both to TelegramAccount.WebhookSecret).
        var headerToken = Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
        if (!BusinessOS.WebApi.Webhooks.WebhookSecurity.SecretsEqual(headerToken, secret))
        {
            return Unauthorized();
        }

        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(ct);
        Request.Body.Position = 0;

        // Stored before answering 200, so a restart cannot lose an update Telegram already considers delivered.
        // update_id is unique per bot, so a Telegram retry of the same update is stored once.
        await inbox.EnqueueAsync(WebhookProviders.Telegram, "update", UpdateKey(secret, rawBody),
            InboundWebhookProcessor.Write(new TelegramWebhookPayload(secret, rawBody)), ct);

        return Ok(new { received = true });
    }

    private static string? UpdateKey(string secret, string rawBody)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(rawBody);
            return doc.RootElement.TryGetProperty("update_id", out var id) && id.TryGetInt64(out var value)
                ? $"{InboundWebhookInbox.Hash(secret)}:{value}"
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
