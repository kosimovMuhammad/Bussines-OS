using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// One employee's working day: when they started (and how late, against the company schedule), breaks,
// when they finished and what they report. Date is the local calendar day in the company time zone.
// A day left open overnight is closed automatically at the scheduled end (AutoClosed).
public class WorkDay : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public User User { get; set; } = null!;
    public string? BranchId { get; set; }
    public DateOnly Date { get; set; }
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAt { get; set; }
    public DateTime? PausedAt { get; set; }
    public int BreakMinutes { get; set; }
    public int LateMinutes { get; set; }
    public bool AutoClosed { get; set; }
    public double? StartLatitude { get; set; }
    public double? StartLongitude { get; set; }
    public double? StartAccuracy { get; set; }
    public double? EndLatitude { get; set; }
    public double? EndLongitude { get; set; }
    public string? Report { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
