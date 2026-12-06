using BusinessOS.Application.Abstraction;
using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace BusinessOS.Infrastructure.Mail;

public class SmtpMailService(IConfiguration configuration, ILogger<SmtpMailService> logger) : IMailService
{
    public async Task SendInviteEmailAsync(string to, string name, string companyName, string code, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (settings is null)
        {
            logger.LogWarning("EmailSettings:Smtp:Host not configured - skipping invite email to {To} (code: {Code})", to, code);
            return;
        }

        // The button opens the invite page with the email already filled in; the person types the code there.
        // The code is NOT in the link, so a forwarded/previewed link alone does not sign anyone in.
        var frontendUrl = (configuration["FRONTEND_URL"] ?? "http://localhost:5173").TrimEnd('/');
        var link = $"{frontendUrl}/accept-invite?email={Uri.EscapeDataString(to)}";
        var safeName = WebUtility.HtmlEncode(name);
        var safeCompany = WebUtility.HtmlEncode(companyName);
        var safeLink = WebUtility.HtmlEncode(link);

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(settings.Value.FromName, settings.Value.FromEmail));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = $"You've been invited to {companyName} on BusinessOS";
        message.Body = new TextPart("html")
        {
            Text = $"<p>Hi {safeName},</p>" +
                   $"<p>You've been invited to join <strong>{safeCompany}</strong> on BusinessOS.</p>" +
                   $"<p><a href=\"{safeLink}\" style=\"display:inline-block;padding:10px 18px;border-radius:8px;background:#5b5bd6;color:#ffffff;text-decoration:none;font-weight:600;\">Join {safeCompany}</a></p>" +
                   $"<p>Then enter this code together with your email:</p>" +
                   $"<p style=\"font-size:24px;font-weight:bold;letter-spacing:4px;\">{code}</p>" +
                   $"<p>The code is valid for 7 days. If the button does not work, open {safeLink}</p>",
        };

        await SendAsync(settings.Value, message, cancellationToken);
    }

    public async Task SendVerificationCodeEmailAsync(string to, string name, string code, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (settings is null)
        {
            logger.LogWarning("EmailSettings:Smtp:Host not configured - skipping verification email to {To} (code: {Code})", to, code);
            return;
        }

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(settings.Value.FromName, settings.Value.FromEmail));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = "Your BusinessOS verification code";
        message.Body = new TextPart("html")
        {
            Text = $"<p>Hi {name},</p>" +
                   $"<p>Your verification code is:</p>" +
                   $"<p style=\"font-size:24px;font-weight:bold;\">{code}</p>" +
                   $"<p>This code expires in 15 minutes.</p>",
        };

        await SendAsync(settings.Value, message, cancellationToken);
    }

    public async Task SendNotificationEmailAsync(string to, string name, string title, string body, CancellationToken cancellationToken = default)
    {
        var settings = ReadSettings();
        if (settings is null)
        {
            logger.LogWarning("EmailSettings:Smtp:Host not configured - skipping notification email to {To} ({Title})", to, title);
            return;
        }

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(settings.Value.FromName, settings.Value.FromEmail));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = title;
        message.Body = new TextPart("html")
        {
            Text = $"<p>Hi {name},</p>" +
                   $"<p>{body}</p>",
        };

        await SendAsync(settings.Value, message, cancellationToken);
    }

    // Brevo's HTTPS API is used when BREVO_API_KEY is set. Hosts such as Render's free tier block outgoing
    // SMTP ports (25/465/587), so SMTP times out there while HTTPS works.
    private static readonly HttpClient BrevoClient = new() { BaseAddress = new Uri("https://api.brevo.com/"), Timeout = TimeSpan.FromSeconds(30) };

    private async Task SendAsync(SmtpSettings settings, MimeMessage message, CancellationToken cancellationToken)
    {
        var brevoKey = configuration["BREVO_API_KEY"];
        if (!string.IsNullOrWhiteSpace(brevoKey))
        {
            await SendViaBrevoAsync(brevoKey.Trim(), message, cancellationToken);
            return;
        }

        using var client = new SmtpClient();
        await client.ConnectAsync(settings.Host, settings.Port, settings.UseSsl ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.Auto, cancellationToken);

        if (!string.IsNullOrEmpty(settings.Username))
        {
            await client.AuthenticateAsync(settings.Username, settings.Password ?? string.Empty, cancellationToken);
        }

        await client.SendAsync(message, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    private static async Task SendViaBrevoAsync(string apiKey, MimeMessage message, CancellationToken cancellationToken)
    {
        var from = message.From.Mailboxes.First();
        var payload = new
        {
            sender = new { name = from.Name, email = from.Address },
            to = message.To.Mailboxes.Select(m => new { email = m.Address }).ToArray(),
            subject = message.Subject,
            htmlContent = message.HtmlBody ?? message.TextBody ?? string.Empty,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "v3/smtp/email")
        {
            Content = System.Net.Http.Json.JsonContent.Create(payload),
        };
        request.Headers.Add("api-key", apiKey);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await BrevoClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Brevo rejected the email: {(int)response.StatusCode} {body}");
        }
    }

    private SmtpSettings? ReadSettings()
    {
        var section = configuration.GetSection("EmailSettings");
        var host = section["Smtp:Host"];
        if (string.IsNullOrEmpty(host) && string.IsNullOrWhiteSpace(configuration["BREVO_API_KEY"]))
        {
            return null;
        }

        var port = int.TryParse(section["Smtp:Port"], out var parsedPort) ? parsedPort : 587;
        var useSsl = !bool.TryParse(section["Smtp:UseSsl"], out var parsedUseSsl) || parsedUseSsl;

        var senderEmail = section["Sender:Email"];
        var senderName = section["Sender:Name"];
        return new SmtpSettings(
            host ?? string.Empty,
            port,
            useSsl,
            section["Credentials:Username"],
            section["Credentials:Password"],
            string.IsNullOrWhiteSpace(senderEmail) ? "no-reply@businessos.local" : senderEmail,
            string.IsNullOrWhiteSpace(senderName) ? "BusinessOS" : senderName);
    }

    private readonly record struct SmtpSettings(string Host, int Port, bool UseSsl, string? Username, string? Password, string FromEmail, string FromName);
}
