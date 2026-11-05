using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// Exactly one of UserId (CRM user) / ExternalSenderId (customer on the provider side) is set;
// enforced by a check constraint and two partial unique indexes.
public class MessageReaction : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string CommunicationId { get; set; } = string.Empty;
    public Communication Communication { get; set; } = null!;
    public string? UserId { get; set; }
    public string? ExternalSenderId { get; set; }
    public string Emoji { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
