using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// Online booking: a public page where a client picks a service, a free time and (optionally) a person, and books
// it without calling. A booking becomes a calendar meeting for that person, linked to the client's contact.
// Hours default to the company work schedule; a page may narrow them.
public class BookingPage : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Location { get; set; }
    public string Color { get; set; } = "#8B1E1E";
    public List<string> StaffUserIds { get; set; } = new();
    public int SlotMinutes { get; set; } = 30;
    public int MinNoticeMinutes { get; set; } = 60;
    public int MaxDaysAhead { get; set; } = 30;
    public TimeOnly? DayStart { get; set; }
    public TimeOnly? DayEnd { get; set; }
    public bool CreateDeal { get; set; }
    public string? Tag { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<BookingService> Services { get; set; } = new List<BookingService>();
}

public class BookingService
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string BookingPageId { get; set; } = string.Empty;
    public BookingPage BookingPage { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public int DurationMinutes { get; set; } = 30;
    public decimal? Price { get; set; }
    public int SortOrder { get; set; }
}
