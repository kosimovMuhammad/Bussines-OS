using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

public class CommunicationEdit : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string CommunicationId { get; set; } = string.Empty;
    public Communication Communication { get; set; } = null!;
    public string PreviousContent { get; set; } = string.Empty;
    public string? EditedByUserId { get; set; }
    public DateTime EditedAt { get; set; } = DateTime.UtcNow;
}
