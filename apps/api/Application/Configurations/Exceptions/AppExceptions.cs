namespace BusinessOS.Application.Configurations.Exceptions;

public class NotFoundException(string message) : Exception(message);

public class ForbiddenException(string message) : Exception(message);

public class ConflictException(string message) : Exception(message);

public class BadRequestException(string message) : Exception(message);

public class UnauthorizedAppException(string message) : Exception(message);

// Provider rejected the send with a non-2xx status - carries enough of the provider's
// response for callers to classify it (auth expired vs rate-limited vs genuine rejection)
// without ever re-parsing a raw HTTP response. IsTimeout distinguishes "we never got a
// response at all" (network/timeout) from "we got a response and it was an error".
public class ExternalServiceException(string message) : Exception(message)
{
    public int? ProviderStatusCode { get; init; }
    /// <summary>The provider's own error code (Meta: error.code), when it sent one.</summary>
    public string? ProviderErrorCode { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public bool IsTimeout { get; init; }
}

// Upstream provider is rate-limiting us (HTTP 429) - maps to 429 with an optional
// Retry-After header via the exception handling middleware.
public class RateLimitedException(string message, int? retryAfterSeconds = null) : Exception(message)
{
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

// Our own request to the provider never completed (network error/timeout) - distinct from
// ExternalServiceException's default 502 because there's no upstream error to relay, just
// "try again".
public class ServiceUnavailableException(string message) : Exception(message);

// Provider reached and responded, but rejected the send itself (invalid recipient, blocked,
// template not approved, etc.) - as opposed to an auth/rate-limit/network problem.
public class SendRejectedException(string message) : Exception(message);

// Meta's structured error payload (error.message/code/fbtrace_id), kept as an
// ExternalServiceException subtype so it maps to 502 via the existing middleware switch
// without a dedicated case, while still carrying enough detail for structured logging.
public class WhatsAppApiException(string message, string? metaErrorCode = null, string? fbTraceId = null) : ExternalServiceException(message)
{
    public string? MetaErrorCode { get; } = metaErrorCode;
    public string? FbTraceId { get; } = fbTraceId;
}

// A WhatsApp Embedded Signup failure with a STABLE machine-readable Code (see
// WhatsAppOnboardingErrors) that the frontend maps to its own translated text. Rendered by the
// exception middleware as { statusCode, error, message: { code, message } } - the same shape
// LimitExceededException uses. Message is a safe, human-readable English fallback; internal
// exception text is never put in it.
public class WhatsAppOnboardingException(string code, string message, int statusCode = 422) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public class ValidationAppException(IReadOnlyList<string> errors) : Exception("Validation failed")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

public class LimitExceededException(string metricKey, int limit, int current)
    : Exception($"Plan limit exceeded for '{metricKey}': {current}/{limit}")
{
    public string MetricKey { get; } = metricKey;
    public int Limit { get; } = limit;
    public int Current { get; } = current;
}

// A failure with a STABLE machine-readable Code the frontend maps to its own translated text (same
// wire shape as WhatsAppOnboardingException: { statusCode, error, message: { code, message } }).
// Message is a safe English fallback; internal exception text is never put in it.
public class CodedAppException(string code, string message, int statusCode = 422) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

// The PROVIDER (Gmail, Outlook, Meta, Telegram, SMS) refused our stored credentials: the connected account must be
// reconnected. Deliberately NOT an HTTP 401 - that status means "your CRM session expired" to the frontend, which would
// refresh the session and retry (or sign the user out) for a problem that has nothing to do with their session.
public class ProviderUnauthorizedException(string channel)
    : CodedAppException("provider_unauthorized", $"Reconnect your {channel} account", 422)
{
    public string Channel { get; } = channel;
}

// The channel's API cannot do this (e.g. editing a sent Instagram message). 422 + code
// "channel_feature_not_supported" so the UI can hide/disable the action with a translated reason.
public class ChannelFeatureNotSupportedException(string channel, string feature)
    : CodedAppException("channel_feature_not_supported", $"{channel} does not support '{feature}'.", 422)
{
    public string Channel { get; } = channel;
    public string Feature { get; } = feature;
}
