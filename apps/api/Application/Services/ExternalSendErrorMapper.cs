using BusinessOS.Application.Configurations.Exceptions;

namespace BusinessOS.Application.Services;

// Turns a low-level ExternalServiceException (thrown by the WhatsApp/Telegram/Instagram/Email
// provider clients) into the AppException each of the four send paths should actually surface -
// same classification logic for all of them, so a caller only ever has to catch
// ExternalServiceException and call Map. ex.Message is always the provider's already-sanitized
// error text (never raw body/stack trace - see each client's ParseError/ParseMetaError), so it's
// safe to relay directly.
public static class ExternalSendErrorMapper
{
    public static Exception Map(string channel, ExternalServiceException ex)
    {
        if (ex.IsTimeout)
        {
            return new ServiceUnavailableException("Service temporarily unavailable, try again");
        }

        if (ProviderErrors.IsOutsideWindow(ex))
        {
            return new CodedAppException("outside_messaging_window", $"{channel} allows replies only within 24 hours of the customer's last message.", 422);
        }

        if (ProviderErrors.IsUnauthorized(ex))
        {
            // 422 provider_unauthorized, never 401 (see ProviderUnauthorizedException).
            return new ProviderUnauthorizedException(channel);
        }

        if (ex.ProviderStatusCode == 429)
        {
            return new RateLimitedException($"{channel} rate limit exceeded, try again later", ex.RetryAfterSeconds);
        }

        return new SendRejectedException(ex.Message);
    }
}
