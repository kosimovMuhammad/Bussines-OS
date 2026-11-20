using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A lead form for the company's website. Visitors submit it through a public key (no login); each
// submission finds or creates the contact, opens a deal on the chosen stage and gives the owner a task.
public class WebForm : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string ButtonText { get; set; } = string.Empty;
    public string SuccessMessage { get; set; } = string.Empty;
    public bool AskEmail { get; set; } = true;
    public bool AskPhone { get; set; } = true;
    public bool AskCompany { get; set; }
    public bool AskMessage { get; set; } = true;
    public bool CreateDeal { get; set; } = true;
    public string? PipelineId { get; set; }
    public string? StageId { get; set; }
    // Null: the next Sales user in turn (the same rotation as automatic leads from chats).
    public string? OwnerId { get; set; }
    public string? Tag { get; set; }
    public string Color { get; set; } = "#8B1E1E";
    public bool IsActive { get; set; } = true;
    public int Submissions { get; set; }
    public DateTime? LastSubmissionAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
