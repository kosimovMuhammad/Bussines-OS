using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Application.Services;

/// <summary>Sends one campaign message to one contact; returns the stored message id.</summary>
public interface ICampaignSender
{
    Task<string> SendAsync(ChatActor actor, Contact contact, CommunicationChannel channel, string? subject, string text, CancellationToken ct);
}

/// <summary>Through the chat: open (or find) the contact's conversation on the channel, then send like an agent would.</summary>
public class ChatCampaignSender(IConversationsService conversations, IMessageActionsService actions) : ICampaignSender
{
    public async Task<string> SendAsync(ChatActor actor, Contact contact, CommunicationChannel channel, string? subject, string text, CancellationToken ct)
    {
        var conversation = await conversations.OpenAsync(actor.CompanyId, actor.UserId, new OpenConversationRequest(contact.Id, channel), ct);
        var message = await actions.SendAsync(actor, conversation.Id, new SendMessageRequest(Text: text, Subject: subject), ct);
        return message.Id;
    }
}

/// <summary>
/// Mass mailings ("рассылка"): pick contacts by tag / branch / owner / client company, write one text with
/// {{contact.firstName}}-style placeholders, send it over SMS, WhatsApp, Telegram or email. Recipients are
/// snapshotted at creation; contacts the channel cannot reach are recorded as skipped up front. Sending runs in
/// the background, one message at a time with a short pause, and survives an API restart (see ResumeSendingAsync).
/// </summary>
public class CampaignsService(
    IAppDbContext db,
    IBackgroundTaskQueue queue,
    ILogger<CampaignsService> logger)
{
    public const int MaxRecipients = 5000;
    private static readonly CommunicationChannel[] Supported =
        [CommunicationChannel.Sms, CommunicationChannel.Whatsapp, CommunicationChannel.Telegram, CommunicationChannel.Email];
    private static readonly Role[] Senders = [Role.Owner, Role.Admin, Role.Manager];

    /// <summary>Pause between two messages (providers throttle bursts). Tests set it to zero.</summary>
    public TimeSpan Pace { get; set; } = TimeSpan.FromMilliseconds(400);

    public async Task<CampaignPreviewDto> PreviewAsync(string companyId, CampaignPreviewRequest request, CancellationToken ct = default)
    {
        var problem = await ChannelProblemAsync(companyId, request.Channel, ct);
        var contacts = await AudienceAsync(companyId, request.Audience, ct);
        var reach = await ReachAsync(companyId, request.Channel, contacts, ct);
        var reachable = contacts.Where(c => reach(c)).ToList();
        return new CampaignPreviewDto(contacts.Count, reachable.Count, contacts.Count - reachable.Count,
            reachable.Take(5).Select(NameOf).ToList(), problem);
    }

    public async Task<CampaignDto> CreateAsync(string companyId, string userId, Role? role, CreateCampaignRequest request, CancellationToken ct = default)
    {
        EnsureSender(role);
        var problem = await ChannelProblemAsync(companyId, request.Channel, ct);
        if (problem is not null)
        {
            throw new CodedAppException(problem, "This channel is not connected, so the campaign cannot be sent.", 422);
        }

        var contacts = await AudienceAsync(companyId, request.Audience, ct);
        if (contacts.Count == 0)
        {
            throw new CodedAppException("campaign_no_recipients", "No contacts match this audience.", 422);
        }

        if (contacts.Count > MaxRecipients)
        {
            throw new CodedAppException("campaign_too_many_recipients", $"A campaign can reach at most {MaxRecipients} contacts.", 422);
        }

        var reach = await ReachAsync(companyId, request.Channel, contacts, ct);
        var campaign = new Campaign
        {
            CompanyId = companyId,
            Name = request.Name.Trim(),
            Channel = request.Channel,
            Subject = request.Channel == CommunicationChannel.Email ? request.Subject?.Trim() : null,
            Text = request.Text.Trim(),
            AudienceJson = JsonSerializer.Serialize(request.Audience),
            CreatedById = userId,
            Total = contacts.Count,
        };
        foreach (var c in contacts)
        {
            var ok = reach(c);
            campaign.Recipients.Add(new CampaignRecipient
            {
                CampaignId = campaign.Id,
                ContactId = c.Id,
                ContactName = NameOf(c),
                Status = ok ? CampaignRecipientStatus.Pending : CampaignRecipientStatus.Skipped,
                Error = ok ? null : UnreachableReason(request.Channel),
            });
        }

        campaign.Skipped = campaign.Recipients.Count(r => r.Status == CampaignRecipientStatus.Skipped);
        if (campaign.Skipped == campaign.Total)
        {
            throw new CodedAppException("campaign_no_reachable_recipients", "None of these contacts can be reached on this channel.", 422);
        }

        db.Campaigns.Add(campaign);
        await db.SaveChangesAsync(ct);
        await QueueAsync(campaign.Id);
        return (await ListCoreAsync(db.Campaigns.Where(c => c.Id == campaign.Id), ct))[0];
    }

    public async Task<IReadOnlyList<CampaignDto>> ListAsync(string companyId, CancellationToken ct = default) =>
        await ListCoreAsync(db.Campaigns.Where(c => c.CompanyId == companyId).OrderByDescending(c => c.CreatedAt).Take(100), ct);

    public async Task<CampaignDetailDto> GetAsync(string companyId, string id, CancellationToken ct = default)
    {
        var dto = (await ListCoreAsync(db.Campaigns.Where(c => c.Id == id && c.CompanyId == companyId), ct)).FirstOrDefault()
            ?? throw new NotFoundException("Campaign not found");
        var recipients = await db.CampaignRecipients.Where(r => r.CampaignId == id)
            .OrderBy(r => r.Status == CampaignRecipientStatus.Failed ? 0 : r.Status == CampaignRecipientStatus.Pending ? 1 : r.Status == CampaignRecipientStatus.Skipped ? 2 : 3)
            .ThenBy(r => r.ContactName)
            .Take(MaxRecipients)
            .Select(r => new CampaignRecipientDto(r.Id, r.ContactId, r.ContactName, r.Status, r.Error, r.SentAt))
            .ToListAsync(ct);
        return new CampaignDetailDto(dto, recipients);
    }

    public async Task<CampaignDto> CancelAsync(string companyId, Role? role, string id, CancellationToken ct = default)
    {
        EnsureSender(role);
        var campaign = await db.Campaigns.FirstOrDefaultAsync(c => c.Id == id && c.CompanyId == companyId, ct)
            ?? throw new NotFoundException("Campaign not found");
        if (campaign.Status != CampaignStatus.Sending)
        {
            throw new CodedAppException("campaign_not_sending", "Only a campaign that is still sending can be stopped.", 409);
        }

        campaign.Status = CampaignStatus.Cancelled;
        campaign.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return (await ListCoreAsync(db.Campaigns.Where(c => c.Id == id), ct))[0];
    }

    /// <summary>Background: sends the pending recipients one by one; stops as soon as the campaign is cancelled.</summary>
    public async Task ProcessAsync(string campaignId, ICampaignSender sender, ICurrentTenantContext tenant, CancellationToken ct)
    {
        var campaign = await db.Campaigns.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == campaignId, ct);
        if (campaign is null || campaign.Status != CampaignStatus.Sending)
        {
            return;
        }

        var author = await db.Users.IgnoreQueryFilters().Where(u => u.Id == campaign.CreatedById).Select(u => new { u.Role, u.BranchId }).FirstOrDefaultAsync(ct);
        var role = author?.Role ?? Role.Owner;
        tenant.Set(campaign.CompanyId, role, null, campaign.CreatedById);
        var actor = new ChatActor(campaign.CompanyId, campaign.CreatedById, role);

        while (!ct.IsCancellationRequested)
        {
            var batch = await db.CampaignRecipients.Where(r => r.CampaignId == campaignId && r.Status == CampaignRecipientStatus.Pending)
                .OrderBy(r => r.ContactName).Take(20).ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var recipient in batch)
            {
                // Someone pressed Stop: re-read the status without the tracked copy.
                var status = await db.Campaigns.IgnoreQueryFilters().AsNoTracking().Where(c => c.Id == campaignId).Select(c => c.Status).FirstAsync(ct);
                if (status != CampaignStatus.Sending)
                {
                    return;
                }

                var contact = await db.Contacts.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == recipient.ContactId && c.CompanyId == campaign.CompanyId, ct);
                if (contact is null || contact.IsArchived)
                {
                    recipient.Status = CampaignRecipientStatus.Skipped;
                    recipient.Error = "contact_removed";
                    campaign.Skipped++;
                }
                else
                {
                    try
                    {
                        recipient.CommunicationId = await sender.SendAsync(actor, contact, campaign.Channel, campaign.Subject, Personalise(campaign.Text, contact), ct);
                        recipient.Status = CampaignRecipientStatus.Sent;
                        recipient.SentAt = DateTime.UtcNow;
                        campaign.Sent++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        recipient.Status = CampaignRecipientStatus.Failed;
                        recipient.Error = ex switch
                        {
                            CodedAppException coded => coded.Code,
                            NotFoundException => "not_found",
                            BadRequestException => "bad_request",
                            _ => "send_failed",
                        };
                        campaign.Failed++;
                        logger.LogWarning(ex, "Campaign {CampaignId}: sending to contact {ContactId} failed", campaignId, recipient.ContactId);
                    }
                }

                await db.SaveChangesAsync(ct);
                if (Pace > TimeSpan.Zero)
                {
                    await Task.Delay(Pace, ct);
                }
            }
        }

        if (!ct.IsCancellationRequested && campaign.Status == CampaignStatus.Sending)
        {
            campaign.Status = CampaignStatus.Completed;
            campaign.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>After a restart: queue every campaign that was still sending.</summary>
    public async Task ResumeSendingAsync(CancellationToken ct)
    {
        var ids = await db.Campaigns.IgnoreQueryFilters().Where(c => c.Status == CampaignStatus.Sending).Select(c => c.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            await QueueAsync(id);
        }
    }

    // ---- helpers ----

    public static string Personalise(string text, Contact c)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["contact.firstName"] = c.FirstName,
            ["contact.lastName"] = c.LastName,
            ["contact.name"] = NameOf(c),
            ["contact.company"] = c.CompanyName,
        };
        return TemplateResolver.Resolve(text, values);
    }

    private ValueTask QueueAsync(string campaignId) =>
        queue.QueueAsync(async (sp, ct) =>
            await sp.GetRequiredService<CampaignsService>().ProcessAsync(
                campaignId, sp.GetRequiredService<ICampaignSender>(), sp.GetRequiredService<ICurrentTenantContext>(), ct));

    private static void EnsureSender(Role? role)
    {
        if (role is not { } r || !Senders.Contains(r))
        {
            throw new ForbiddenException("Only Owner/Admin/Manager can send campaigns");
        }
    }

    private static string NameOf(Contact c) => string.Join(' ', new[] { c.FirstName, c.LastName }.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();

    private static string UnreachableReason(CommunicationChannel channel) => channel switch
    {
        CommunicationChannel.Email => "no_email",
        CommunicationChannel.Telegram => "no_telegram_chat",
        _ => "no_phone",
    };

    private async Task<List<Contact>> AudienceAsync(string companyId, CampaignAudienceDto audience, CancellationToken ct)
    {
        var q = db.Contacts.Where(c => c.CompanyId == companyId && !c.IsArchived);
        if (audience.ContactIds is { Count: > 0 } ids)
        {
            q = q.Where(c => ids.Contains(c.Id));
        }

        if (!string.IsNullOrWhiteSpace(audience.BranchId))
        {
            q = q.Where(c => c.BranchId == audience.BranchId);
        }

        if (!string.IsNullOrWhiteSpace(audience.OwnerId))
        {
            q = q.Where(c => c.OwnerId == audience.OwnerId);
        }

        if (!string.IsNullOrWhiteSpace(audience.ClientCompanyId))
        {
            q = q.Where(c => c.ClientCompanyId == audience.ClientCompanyId);
        }

        var contacts = await q.OrderBy(c => c.FirstName).ThenBy(c => c.LastName).Take(MaxRecipients + 1).ToListAsync(ct);

        // Tags in memory: the column is an array on Postgres and JSON in the test database.
        if (audience.Tags is { Count: > 0 } tags)
        {
            var wanted = tags.Select(t => t.Trim().ToLowerInvariant()).ToHashSet();
            contacts = contacts.Where(c => c.Tags.Any(t => wanted.Contains(t.Trim().ToLowerInvariant()))).ToList();
        }

        return contacts;
    }

    private async Task<Func<Contact, bool>> ReachAsync(string companyId, CommunicationChannel channel, List<Contact> contacts, CancellationToken ct)
    {
        switch (channel)
        {
            case CommunicationChannel.Email:
                return c => !string.IsNullOrWhiteSpace(c.Email) && c.Email.Contains('@');
            case CommunicationChannel.Telegram:
                var ids = contacts.Select(c => c.Id).ToList();
                var withChat = (await db.Conversations.IgnoreQueryFilters()
                    .Where(v => v.CompanyId == companyId && v.Channel == CommunicationChannel.Telegram && v.ContactId != null && ids.Contains(v.ContactId))
                    .Select(v => v.ContactId!).Distinct().ToListAsync(ct)).ToHashSet();
                return c => withChat.Contains(c.Id);
            case CommunicationChannel.Sms:
                return c =>
                {
                    try
                    {
                        SmsPhone.Normalize(c.Phone);
                        return true;
                    }
                    catch (CodedAppException)
                    {
                        return false;
                    }
                };
            default:
                return c => WhatsAppPhoneNumberNormalizer.NormalizeForMatching(c.Phone).Length >= 9;
        }
    }

    private async Task<string?> ChannelProblemAsync(string companyId, CommunicationChannel channel, CancellationToken ct) => channel switch
    {
        CommunicationChannel.Sms => await db.SmsAccounts.IgnoreQueryFilters().AnyAsync(a => a.CompanyId == companyId && a.IsActive, ct) ? null : "no_sms_account",
        CommunicationChannel.Whatsapp => await db.WhatsAppAccounts.IgnoreQueryFilters().AnyAsync(a => a.CompanyId == companyId && a.IsActive, ct) ? null : "no_whatsapp_account",
        CommunicationChannel.Telegram => await db.TelegramAccounts.IgnoreQueryFilters().AnyAsync(a => a.CompanyId == companyId, ct) ? null : "no_telegram_account",
        CommunicationChannel.Email => await db.OAuthConnections.IgnoreQueryFilters()
            .AnyAsync(c => c.CompanyId == companyId && (c.Provider == OAuthProvider.Google || c.Provider == OAuthProvider.Microsoft), ct) ? null : "no_email_account",
        _ => Supported.Contains(channel) ? null : "channel_not_supported",
    };

    private static async Task<List<CampaignDto>> ListCoreAsync(IQueryable<Campaign> q, CancellationToken ct) =>
        await q.Select(c => new CampaignDto(
                c.Id, c.Name, c.Channel, c.Subject, c.Text, c.Status, c.CreatedById, c.CreatedBy != null ? c.CreatedBy.Name : null,
                c.Total, c.Sent, c.Failed, c.Skipped, c.Total - c.Sent - c.Failed - c.Skipped, c.CreatedAt, c.CompletedAt))
            .ToListAsync(ct);
}
