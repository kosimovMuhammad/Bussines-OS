using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

public class Branch : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? Country { get; set; }
    public string Timezone { get; set; } = "Asia/Dushanbe";
    public bool IsHeadquarters { get; set; }
    // Monthly revenue plan shown on the dashboard; null = no plan set.
    public decimal? MonthlyRevenueTarget { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
