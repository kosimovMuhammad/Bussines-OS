using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// "Delete for me": the message stays visible to everyone else.
public class MessageHiddenForUser : ITenantScoped
{
    public string CommunicationId { get; set; } = string.Empty;
    public Communication Communication { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public string CompanyId { get; set; } = string.Empty;
    public DateTime HiddenAt { get; set; } = DateTime.UtcNow;
}
