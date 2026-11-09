using BusinessOS.Application.Configurations.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.WebApi.Middleware;

public class ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected before the response was sent - not a server error, nothing to write.
        }
        catch (Exception ex)
        {
            await HandleAsync(context, ex);
        }
    }

    private async Task HandleAsync(HttpContext context, Exception ex)
    {
        var (status, error, message) = ex switch
        {
            ValidationAppException v => (422, "Unprocessable Entity", (object)v.Errors),
            LimitExceededException le => (402, "Payment Required", (object)new { code = "LIMIT_EXCEEDED", metricKey = le.MetricKey, limit = le.Limit, current = le.Current, message = le.Message }),
            NotFoundException nf => (404, "Not Found", (object)nf.Message),
            BadRequestException br => (400, "Bad Request", (object)br.Message),
            ForbiddenException f => (403, "Forbidden", (object)f.Message),
            ConflictException c => (409, "Conflict", (object)c.Message),
            UnauthorizedAppException u => (401, "Unauthorized", (object)u.Message),
            RateLimitedException rl => (429, "Too Many Requests", (object)rl.Message),
            SendRejectedException sr => (422, "Unprocessable Entity", (object)sr.Message),
            ServiceUnavailableException su => (503, "Service Unavailable", (object)su.Message),
            WhatsAppOnboardingException wo => (wo.StatusCode, StatusTitle(wo.StatusCode), (object)new { code = wo.Code, message = wo.Message }),
            CodedAppException ca => (ca.StatusCode, StatusTitle(ca.StatusCode), (object)new { code = ca.Code, message = ca.Message }),
            // Someone saved the same Deal / Contact / Invoice first (stale rowVersion, or a concurrent delete).
            DbUpdateConcurrencyException => (409, "Conflict", (object)new { code = "record_modified", message = "This record was changed by someone else. Reload it and try again." }),
            ExternalServiceException es => (502, "Bad Gateway", (object)es.Message),
            _ => (500, "Internal Server Error", (object)"An unexpected error occurred"),
        };

        if (status == 500)
        {
            logger.LogError(ex, "Unhandled exception");
        }

        if (ex is RateLimitedException { RetryAfterSeconds: { } retryAfterSeconds })
        {
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        if (ex is RateLimitedException { RetryAfterSeconds: { } waitSeconds })
        {
            await context.Response.WriteAsJsonAsync(new { statusCode = status, message, error, retryAfter = waitSeconds });
            return;
        }

        await context.Response.WriteAsJsonAsync(new { statusCode = status, message, error });
    }

    private static string StatusTitle(int status) => status switch
    {
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        401 => "Unauthorized",
        409 => "Conflict",
        422 => "Unprocessable Entity",
        429 => "Too Many Requests",
        503 => "Service Unavailable",
        _ => "Bad Gateway",
    };
}
