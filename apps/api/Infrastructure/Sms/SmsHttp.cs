using BusinessOS.Application.Configurations.Exceptions;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Sms;

// Shared HTTP plumbing for SMS adapters: our own timeouts become IsTimeout (503 for the user), provider HTTP errors keep
// their status code for classification, and neither credentials nor message text / phone numbers are ever logged.
internal static class SmsHttp
{
    public static async Task<(HttpResponseMessage Response, string Body)> SendAsync(HttpClient client, HttpRequestMessage request, ILogger logger, string provider, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "{Provider} SMS request failed to complete", provider);
            throw new ExternalServiceException($"{provider} request timed out or is unreachable") { IsTimeout = true };
        }
    }

    public static ExternalServiceException Rejected(ILogger logger, string provider, HttpResponseMessage response, string? providerMessage)
    {
        logger.LogWarning("{Provider} SMS rejected: status={Status}", provider, (int)response.StatusCode);
        return new ExternalServiceException(providerMessage ?? $"{provider} rejected the SMS ({(int)response.StatusCode})")
        {
            ProviderStatusCode = (int)response.StatusCode,
            RetryAfterSeconds = response.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : null,
        };
    }
}
