using FluentValidation;

namespace BusinessOS.Application.ViewModels.Analytics;

/// <summary>A: the items that make the first 80% of revenue; B: the next 15%; C: the rest.</summary>
public record AbcClassDto(string Class, int Count, decimal Revenue, decimal SharePercent);

/// <summary>
/// Kind: "company" (a client company, its people summed), "contact" (a person with no company) or "product".
/// Id is the client company, contact or product id (null for a product sold by name only).
/// </summary>
public record AbcRowDto(
    int Rank,
    string Kind,
    string? Id,
    string Name,
    decimal Revenue,
    decimal SharePercent,
    decimal CumulativePercent,
    string Class,
    int Purchases,
    decimal? Quantity,
    DateTime? LastPurchaseAt);

public record AbcReportDto(DateOnly From, DateOnly To, string Currency, decimal Total, IReadOnlyList<AbcClassDto> Classes, IReadOnlyList<AbcRowDto> Rows);

/// <summary>
/// A client who used to buy and has gone quiet. Status "lost": no purchase for MinDays or more; "sleeping": not yet
/// that long, but well past their own usual gap between purchases. ContactId is who to call (their latest buyer).
/// </summary>
public record LostClientDto(
    string Kind,
    string Id,
    string Name,
    string ContactId,
    string ContactName,
    string? Phone,
    string? OwnerId,
    string? OwnerName,
    DateTime LastPurchaseAt,
    int DaysSince,
    int Purchases,
    decimal LifetimeRevenue,
    int? AverageIntervalDays,
    string Status,
    bool HasOpenTask);

public record LostClientsDto(int MinDays, string Currency, decimal RevenueAtRisk, IReadOnlyList<LostClientDto> Rows);

public record FollowUpTasksRequest(IReadOnlyList<string> ContactIds, string Title, int DueInDays);

public record FollowUpTasksResultDto(int Created, int Skipped);

public class FollowUpTasksRequestValidator : AbstractValidator<FollowUpTasksRequest>
{
    public FollowUpTasksRequestValidator()
    {
        RuleFor(x => x.ContactIds).NotNull().Must(ids => ids.Count is >= 1 and <= 500).WithMessage("Pick 1 to 500 contacts");
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.DueInDays).InclusiveBetween(0, 365);
    }
}
