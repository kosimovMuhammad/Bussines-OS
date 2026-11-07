using BusinessOS.Application.ViewModels.Users;

namespace BusinessOS.Application.ViewModels;

// Small response bodies that used to be anonymous objects; named so the OpenAPI schema (and generated clients) can see them.
public record SuccessDto(bool Success);

public record ConnectedDto(bool Connected);

public record CountDto(int Count);

public record CompanyPlanDto(string Plan);

// Login / verify / refresh response (the refresh token travels in an HttpOnly cookie, not in the body).
public record AuthSessionDto(string AccessToken, UserDto User);

// Error envelope of every non-2xx response (ExceptionHandlingMiddleware). Message is a string, a string[] (validation) or an
// object { code, message, ... } for coded errors (e.g. channel_feature_not_supported, LIMIT_EXCEEDED).
// RetryAfter (seconds) is present on 429 when the wait is known (also sent as the Retry-After header).
public record ApiErrorDto(int StatusCode, object Message, string Error, int? RetryAfter = null);
