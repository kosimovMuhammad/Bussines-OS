using Microsoft.AspNetCore.RateLimiting;
using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Delivery reports from the SMS gateway. Unauthenticated by design (the gateway cannot send a JWT); the unguessable
// per-account secret in the path identifies the account, exactly like the Telegram webhook. Always answers 200 quickly
// and processes in the background so a gateway never retries because of our latency.
[ApiController]
[Route("webhooks/sms")]
[AllowAnonymous]
[EnableRateLimiting(BusinessOS.WebApi.RateLimiting.RateLimitPolicies.Webhooks)]
public class SmsWebhookController(IInboundWebhookInbox inbox) : ControllerBase
{
    [HttpPost("{secret}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Receive(string secret, CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync(ct);

        await inbox.EnqueueAsync(WebhookProviders.Sms, "callback", null, InboundWebhookProcessor.Write(new SmsCallbackPayload(secret, raw)), ct);
        return Ok(new { received = true });
    }
}
