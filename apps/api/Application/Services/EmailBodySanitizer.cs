using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Html.Dom;
using Ganss.Xss;

namespace BusinessOS.Application.Services;

// Received mail is hostile input. Everything the UI may render goes through here:
//   * scripts, event handlers, iframes/objects/forms, style sheets with expressions ... are removed (HtmlSanitizer defaults),
//   * only http/https/mailto/tel links survive and every link opens safely (target=_blank, rel=noopener noreferrer nofollow),
//   * images that would load from the internet are dropped (tracking pixels / privacy); embedded data: images are kept.
public static partial class EmailBodySanitizer
{
    private static readonly HtmlSanitizer Sanitizer = Build();

    public static string SanitizeHtml(string html) => Sanitizer.Sanitize(html);

    // Plain-text rendition of an HTML body (used when a mail has no text part, and for the conversation preview).
    public static string ToPlainText(string html)
    {
        var withBreaks = BreakRegex().Replace(html, "\n");
        var stripped = TagRegex().Replace(withBreaks, string.Empty);
        var decoded = WebUtility.HtmlDecode(stripped);
        return MultiBlankRegex().Replace(decoded.Replace("\r", string.Empty), "\n\n").Trim();
    }

    private static HtmlSanitizer Build()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "tel", "data" })
        {
            sanitizer.AllowedSchemes.Add(scheme);
        }

        sanitizer.PostProcessNode += (_, e) =>
        {
            switch (e.Node)
            {
                case IHtmlImageElement img when img.Source is not { } src || !src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase):
                    e.ReplacementNodes.Add(e.Document.CreateTextNode(string.Empty));
                    break;
                case IHtmlAnchorElement a:
                    a.SetAttribute("target", "_blank");
                    a.SetAttribute("rel", "noopener noreferrer nofollow");
                    break;
            }
        };
        return sanitizer;
    }

    [GeneratedRegex(@"<\s*(br\s*/?|/p|/div|/tr|/h[1-6]|/li)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiBlankRegex();
}
