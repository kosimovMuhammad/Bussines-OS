using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.WhatsApp;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Template ready to send: provider components + the body text with the variables filled in (stored as the message content).
public record ResolvedWhatsAppTemplate(IReadOnlyList<WhatsAppTemplateComponent> Components, string RenderedText);

public interface IWhatsAppTemplateService
{
    Task<IReadOnlyList<WhatsAppTemplateDto>> ListAsync(string companyId, string? accountId, CancellationToken cancellationToken = default);

    // Validates the request against the APPROVED template of that WhatsApp account (exists, variable counts, media header)
    // and builds the send components. 422 whatsapp_template_not_found | whatsapp_template_variables_mismatch | whatsapp_template_header_media_required.
    Task<ResolvedWhatsAppTemplate> ResolveAsync(string companyId, string? accountId, WhatsAppTemplateRef reference, CancellationToken cancellationToken = default);
}

// Short-lived per-WABA cache of Meta's template list (templates change rarely; Meta rate-limits the list call).
public class WhatsAppTemplateCache
{
    private readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<WhatsAppTemplateInfo> Items)> entries = new();
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(5);

    public bool TryGet(string wabaId, out IReadOnlyList<WhatsAppTemplateInfo> items)
    {
        if (entries.TryGetValue(wabaId, out var e) && DateTime.UtcNow - e.FetchedAt < Ttl)
        {
            items = e.Items;
            return true;
        }

        items = [];
        return false;
    }

    public void Set(string wabaId, IReadOnlyList<WhatsAppTemplateInfo> items) => entries[wabaId] = (DateTime.UtcNow, items);
}

public partial class WhatsAppTemplateService(IAppDbContext db, IWhatsAppClient client, ITokenCipher tokenCipher, WhatsAppTemplateCache cache) : IWhatsAppTemplateService
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")]
    private static partial Regex Placeholder();

    public async Task<IReadOnlyList<WhatsAppTemplateDto>> ListAsync(string companyId, string? accountId, CancellationToken cancellationToken = default)
    {
        var approved = await ApprovedAsync(companyId, accountId, cancellationToken);
        return approved.OrderBy(t => t.Name).ThenBy(t => t.Language).Select(ToDto).ToList();
    }

    public async Task<ResolvedWhatsAppTemplate> ResolveAsync(string companyId, string? accountId, WhatsAppTemplateRef reference, CancellationToken cancellationToken = default)
    {
        var approved = await ApprovedAsync(companyId, accountId, cancellationToken);
        var template = approved.FirstOrDefault(t => t.Name == reference.Name && string.Equals(t.Language, reference.LanguageCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new CodedAppException("whatsapp_template_not_found", $"No approved WhatsApp template '{reference.Name}' ({reference.LanguageCode}) on this account.", 422);

        var bodyVars = Variables(template.BodyText);
        var headerVars = template.HeaderFormat?.ToUpperInvariant() == "TEXT" ? Variables(template.HeaderText) : [];
        var values = reference.Variables ?? [];
        var headerValues = reference.HeaderVariables ?? [];
        if (values.Count != bodyVars.Count || headerValues.Count != headerVars.Count || values.Concat(headerValues).Any(string.IsNullOrWhiteSpace))
        {
            throw new CodedAppException("whatsapp_template_variables_mismatch",
                $"Template '{template.Name}' needs {bodyVars.Count} body and {headerVars.Count} header variable(s), all non-empty.", 422);
        }

        var components = new List<WhatsAppTemplateComponent>();
        var mediaFormat = template.HeaderFormat?.ToUpperInvariant();
        if (mediaFormat is "IMAGE" or "VIDEO" or "DOCUMENT")
        {
            if (!Uri.TryCreate(reference.HeaderMediaUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new CodedAppException("whatsapp_template_header_media_required", $"Template '{template.Name}' has a {mediaFormat} header: pass headerMediaUrl (public https URL).", 422);
            }

            components.Add(new WhatsAppTemplateComponent("header", [new WhatsAppTemplateParameter(mediaFormat.ToLowerInvariant(), reference.HeaderMediaUrl!)]));
        }
        else if (headerVars.Count > 0)
        {
            components.Add(new WhatsAppTemplateComponent("header", Params(headerVars, headerValues)));
        }

        if (bodyVars.Count > 0)
        {
            components.Add(new WhatsAppTemplateComponent("body", Params(bodyVars, values)));
        }

        var rendered = Placeholder().Replace(template.BodyText, m =>
        {
            var i = bodyVars.IndexOf(m.Groups[1].Value);
            return i >= 0 && i < values.Count ? values[i] : m.Value;
        });
        return new ResolvedWhatsAppTemplate(components, rendered);
    }

    private static List<WhatsAppTemplateParameter> Params(List<string> names, IReadOnlyList<string> values) =>
        names.Select((n, i) => new WhatsAppTemplateParameter("text", values[i], IsNamed(names) ? n : null)).ToList();

    private static bool IsNamed(List<string> names) => names.Any(n => !n.All(char.IsDigit));

    private static List<string> Variables(string? text) =>
        text is null ? [] : Placeholder().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();

    private async Task<IReadOnlyList<WhatsAppTemplateInfo>> ApprovedAsync(string companyId, string? accountId, CancellationToken cancellationToken)
    {
        var query = db.WhatsAppAccounts.Where(a => a.CompanyId == companyId && a.IsActive);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            query = query.Where(a => a.Id == accountId);
        }

        var account = await query.OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(cancellationToken)
            ?? throw new CodedAppException("no_whatsapp_account", "No WhatsApp account is connected.", 422);

        if (!cache.TryGet(account.WabaId, out var all))
        {
            all = await client.GetMessageTemplatesAsync(tokenCipher.Decrypt(account.EncryptedAccessToken), account.WabaId, cancellationToken);
            cache.Set(account.WabaId, all);
        }

        return all.Where(t => string.Equals(t.Status, "APPROVED", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static WhatsAppTemplateDto ToDto(WhatsAppTemplateInfo t)
    {
        var body = Variables(t.BodyText);
        var header = t.HeaderFormat?.ToUpperInvariant() == "TEXT" ? Variables(t.HeaderText) : [];
        return new WhatsAppTemplateDto(t.Name, t.Language, t.Category, t.Status, t.BodyText, body, IsNamed(body) ? "named" : "positional",
            t.HeaderFormat, t.HeaderText, header, t.FooterText, t.Buttons.Select(b => new WhatsAppTemplateButtonDto(b.Type, b.Text, b.Url)).ToList());
    }
}
