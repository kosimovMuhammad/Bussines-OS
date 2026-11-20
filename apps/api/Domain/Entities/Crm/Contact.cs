using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

public class Contact : IActivityLoggable, IArchivable, IBranchScoped, IVersioned
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Guid RowVersion { get; set; } = Guid.NewGuid();
    public Company Company { get; set; } = null!;
    // Null = not assigned to a branch - visible to every branch admin until claimed (see
    // DataContext's branch query filter). Only Role.Owner can assign/reassign this.
    public string? BranchId { get; set; }
    public Branch? Branch { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Position { get; set; }
    public string? CompanyName { get; set; }
    /// <summary>The client organisation this person works for (set when CompanyName matches one, or linked by hand).</summary>
    public string? ClientCompanyId { get; set; }
    public ClientCompany? ClientCompany { get; set; }
    public string? Notes { get; set; }
    public NameSource NameSource { get; set; } = NameSource.Manual;
    public string? OwnerId { get; set; }
    public User? Owner { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool IsArchived { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Deal> Deals { get; set; } = new List<Deal>();
    public ICollection<TaskItem> Tasks { get; set; } = new List<TaskItem>();
    public ICollection<Communication> Communications { get; set; } = new List<Communication>();
    public ICollection<Invoice> Invoices { get; set; } = new List<Invoice>();
    public ICollection<FileAsset> Files { get; set; } = new List<FileAsset>();
    public ICollection<Meeting> Meetings { get; set; } = new List<Meeting>();
    public ICollection<AiEmailDraft> AiEmailDrafts { get; set; } = new List<AiEmailDraft>();
}
