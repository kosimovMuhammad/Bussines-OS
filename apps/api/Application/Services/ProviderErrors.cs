using BusinessOS.Application.Configurations.Exceptions;

namespace BusinessOS.Application.Services;

// Meta answers 403 both for a dead token and for "you may not message this person now". Only the
// first one means the account must be reconnected; the second is the 24-hour messaging window
// (or the customer never wrote), which a reconnect would not fix.
public static class ProviderErrors
{
    // Meta: 190 invalid/expired token, 102 session, 463/467 expired/invalid session
    private static readonly HashSet<string> AuthCodes = ["190", "102", "463", "467"];

    // Meta: 10 / 200 / 230 permission for this recipient, 551 person unavailable, 2534022 outside the window
    private static readonly HashSet<string> WindowCodes = ["10", "200", "230", "551", "2534022", "2018278"];

    private static string? CodeOf(ExternalServiceException ex) =>
        ex.ProviderErrorCode ?? (ex as WhatsAppApiException)?.MetaErrorCode;

    public static bool IsOutsideWindow(ExternalServiceException ex) =>
        CodeOf(ex) is { } code && WindowCodes.Contains(code);

    public static bool IsUnauthorized(ExternalServiceException ex)
    {
        if (IsOutsideWindow(ex))
        {
            return false;
        }

        var code = CodeOf(ex);
        return ex.ProviderStatusCode == 401
               || (code is not null && AuthCodes.Contains(code))
               || (ex.ProviderStatusCode == 403 && code is null);
    }
}
