using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

/// <summary>
/// A client organisation (B2B buyer) with several people in it. Not to be confused with <see cref="Company"/>,
/// the tenant that uses the app. Contacts point at it through Contact.ClientCompanyId; a contact's free-text
/// CompanyName that equals a client company's name links to it automatically.
/// </summary>
public class ClientCompany : IActivityLoggable, IArchivable
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    /// <summary>Trimmed, lower-case Name: one client company per name in a tenant.</summary>
    public string NormalizedName { get; set; } = string.Empty;
    /// <summary>ИНН / tax number</summary>
    public string? TaxId { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Address { get; set; }
    public string? Industry { get; set; }
    public string? Notes { get; set; }
    public string? OwnerId { get; set; }
    public User? Owner { get; set; }
    public bool IsArchived { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Contact> Contacts { get; set; } = new List<Contact>();

    public static string Normalize(string name) => name.Trim().ToLowerInvariant();
}
