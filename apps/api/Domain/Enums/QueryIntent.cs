namespace BusinessOS.Domain.Enums;

// Stored as int - append only, never renumber.
public enum QueryIntent
{
    StaleContacts,
    TopSalesperson,
    RevenueByPeriod,
    Unknown,
    RevenueByBranch,
    TopClients,
    AverageCheck,
    UnpaidInvoices,
    DealsByStage,
}
