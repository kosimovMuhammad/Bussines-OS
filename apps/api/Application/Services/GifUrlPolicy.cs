namespace BusinessOS.Application.Services;

// A GIF to send is downloaded by OUR server from a URL the client names, so only the GIF provider CDN hosts are accepted
// (https, no userinfo, default port) - otherwise the field would be a server-side request forgery primitive.
public static class GifUrlPolicy
{
    private const string Suffix = ".giphy.com";

    public static bool IsAllowed(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
        {
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        if (host is "i.giphy.com" or "media.giphy.com")
        {
            return true;
        }

        // media0.giphy.com .. media999.giphy.com
        if (!host.StartsWith("media", StringComparison.Ordinal) || !host.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var digits = host["media".Length..^Suffix.Length];
        return digits.Length is > 0 and <= 3 && digits.All(char.IsAsciiDigit);
    }
}
