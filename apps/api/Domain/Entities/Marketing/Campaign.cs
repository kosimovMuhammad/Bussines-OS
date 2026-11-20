using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A mass mailing: one text (personalised per contact) sent over one channel to a snapshot of contacts.
// Each message goes through the normal chat send path, so it shows up in the contact's conversation.
public class Campaign : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public CommunicationChannel Channel { get; set; }
    public string? Subject { get; set; }
    public string Text { get; set; } = string.Empty;
    public string AudienceJson { get; set; } = "{}";
    public CampaignStatus Status { get; set; } = CampaignStatus.Sending;
    public string CreatedById { get; set; } = string.Empty;
    public User? CreatedBy { get; set; }
    public int Total { get; set; }
    public int Sent { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }

    public ICollection<CampaignRecipient> Recipients { get; set; } = new List<CampaignRecipient>();
}

public class CampaignRecipient
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = string.Empty;
    public Campaign Campaign { get; set; } = null!;
    public string ContactId { get; set; } = string.Empty;
    public string ContactName { get; set; } = string.Empty;
    public CampaignRecipientStatus Status { get; set; } = CampaignRecipientStatus.Pending;
    public string? Error { get; set; }
    public string? CommunicationId { get; set; }
    public DateTime? SentAt { get; set; }
}
