using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using BusinessOS.WebApi.Controllers;
using BusinessOS.WebApi.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BusinessOS.Tests.Unit;

public class RateLimitPolicyTests
{
    private static HttpContext Request(string ip, string? userId = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (userId is not null)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], "test"));
        }

        return context;
    }

    private static PartitionedRateLimiter<HttpContext> Ai(int limit) =>
        PartitionedRateLimiter.Create<HttpContext, string>(c => RateLimitPolicies.AiPartition(c, limit));

    private static PartitionedRateLimiter<HttpContext> Webhooks(int limit) =>
        PartitionedRateLimiter.Create<HttpContext, string>(c => RateLimitPolicies.WebhookPartition(c, limit));

    private static bool Allowed(PartitionedRateLimiter<HttpContext> limiter, HttpContext context)
    {
        using var lease = limiter.AttemptAcquire(context);
        return lease.IsAcquired;
    }

    // ---- /ai/*: per signed-in user ----

    [Fact]
    public void Ai_AUserIsLimitedPerMinute_AndOtherUsersAreNotAffected()
    {
        using var limiter = Ai(3);

        Assert.True(Allowed(limiter, Request("10.0.0.1", "alice")));
        Assert.True(Allowed(limiter, Request("10.0.0.1", "alice")));
        Assert.True(Allowed(limiter, Request("10.0.0.1", "alice")));
        Assert.False(Allowed(limiter, Request("10.0.0.1", "alice")));

        Assert.True(Allowed(limiter, Request("10.0.0.1", "bob"))); // same IP (office NAT), different user
    }

    [Fact]
    public void Ai_TheSameUserFromAnotherIp_SharesTheBucket()
    {
        using var limiter = Ai(2);

        Assert.True(Allowed(limiter, Request("10.0.0.1", "alice")));
        Assert.True(Allowed(limiter, Request("10.0.0.2", "alice")));
        Assert.False(Allowed(limiter, Request("10.0.0.3", "alice")));
    }

    [Fact]
    public void Ai_AnAnonymousCallerIsBucketedByIp()
    {
        using var limiter = Ai(1);

        Assert.True(Allowed(limiter, Request("10.0.0.1")));
        Assert.False(Allowed(limiter, Request("10.0.0.1")));
        Assert.True(Allowed(limiter, Request("10.0.0.2")));
    }

    // ---- auth: per IP (was one global counter) ----

    [Fact]
    public void Auth_IsLimitedPerClientIp_SoOneClientCannotLockEveryoneOut()
    {
        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(c => RateLimitPolicies.AuthPartition(c, 5));

        for (var i = 0; i < 5; i++)
        {
            Assert.True(Allowed(limiter, Request("198.51.100.1")));
        }

        Assert.False(Allowed(limiter, Request("198.51.100.1")));
        Assert.True(Allowed(limiter, Request("198.51.100.2"))); // a different client is unaffected
    }

    [Fact]
    public void Auth_DefaultIsFivePerMinute() => Assert.Equal(5, RateLimitPolicies.DefaultAuthPerMinute);

    // ---- webhooks: per IP ----

    [Fact]
    public void Webhooks_AreLimitedPerClientIp()
    {
        using var limiter = Webhooks(2);

        Assert.True(Allowed(limiter, Request("203.0.113.5")));
        Assert.True(Allowed(limiter, Request("203.0.113.5")));
        Assert.False(Allowed(limiter, Request("203.0.113.5")));
        Assert.True(Allowed(limiter, Request("203.0.113.6")));
    }

    [Fact]
    public void ALimitOfZeroOrLess_DisablesThePolicy()
    {
        using var limiter = Webhooks(0);
        for (var i = 0; i < 50; i++)
        {
            Assert.True(Allowed(limiter, Request("203.0.113.5")));
        }
    }

    [Fact]
    public void Defaults_AreGenerousForWebhooksAndTightForAi()
    {
        Assert.Equal(600, RateLimitPolicies.DefaultWebhooksPerMinute);
        Assert.Equal(30, RateLimitPolicies.DefaultAiPerMinute);
    }

    // ---- the 429 answer ----

    [Fact]
    public async Task ARejectedRequest_Gets429InTheApiErrorEnvelope_WithRetryAfter()
    {
        using var limiter = Webhooks(1);
        var context = Request("203.0.113.5");
        context.Response.Body = new MemoryStream();
        using var first = limiter.AttemptAcquire(context);
        using var rejectedLease = limiter.AttemptAcquire(context);
        Assert.False(rejectedLease.IsAcquired);

        await RateLimitPolicies.WriteRejectionAsync(new OnRejectedContext { HttpContext = context, Lease = rejectedLease }, CancellationToken.None);

        Assert.Equal(429, context.Response.StatusCode);
        Assert.True(int.Parse(context.Response.Headers.RetryAfter.ToString()) is >= 1 and <= 60);
        context.Response.Body.Position = 0;
        using var json = JsonDocument.Parse(context.Response.Body);
        Assert.Equal(429, json.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal("Too Many Requests", json.RootElement.GetProperty("error").GetString());
        Assert.True(json.RootElement.GetProperty("retryAfter").GetInt32() >= 1);
    }

    // ---- the policies are actually applied ----

    private static IEnumerable<Type> Controllers() =>
        typeof(AiController).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);

    [Fact]
    public void EveryUnauthenticatedProviderWebhook_IsRateLimited()
    {
        var inbound = Controllers()
            .Where(t => t.GetCustomAttribute<AllowAnonymousAttribute>() is not null
                        && t.GetCustomAttribute<RouteAttribute>()?.Template.StartsWith("webhooks/") == true)
            .ToList();

        Assert.True(inbound.Count >= 6, $"expected the inbound webhook controllers, found {inbound.Count}");
        foreach (var controller in inbound)
        {
            Assert.Equal(RateLimitPolicies.Webhooks, controller.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);
        }
    }

    [Fact]
    public void TheAiController_IsRateLimitedPerUser()
    {
        Assert.Equal(RateLimitPolicies.Ai, typeof(AiController).GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);
    }
}
