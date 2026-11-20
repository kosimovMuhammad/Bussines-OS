using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Deals;

public record CreateDealRequest(
    string ContactId,
    string Title,
    decimal Value = 0,
    string Currency = "TJS",
    DealStage Stage = DealStage.Lead,
    int? Probability = null,
    DateTime? ExpectedCloseDate = null,
    string? OwnerId = null,
    string? PipelineId = null,
    string? StageId = null);

public record UpdateDealRequest(
    string? ContactId,
    string? Title,
    decimal? Value,
    string? Currency,
    int? Probability,
    DateTime? ExpectedCloseDate,
    string? OwnerId,
    string? RowVersion = null);

// LostReason is optional here (kept for older clients); POST /deals/{id}/move requires it for Lost stages.
public record UpdateDealStageRequest(DealStage Stage, string? LostReason = null, string? RowVersion = null);

public record QueryDealsRequest(DealStage? Stage, string? OwnerId, bool IncludeArchived = false, string? ContactId = null, string? PipelineId = null, string? StageId = null);

public record DealDto(
    string Id,
    string CompanyId,
    string ContactId,
    string ContactName,
    string Title,
    decimal Value,
    string Currency,
    string Stage,
    int Probability,
    DateTime? ExpectedCloseDate,
    string? OwnerId,
    string? OwnerName,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool IsArchived = false,
    string? PipelineId = null,
    string? StageId = null,
    string? StageName = null,
    string? StageType = null,
    string? StageColor = null,
    string? LostReason = null,
    string? RowVersion = null,
    NextStepDto? NextStep = null,
    /// <summary>none | overdue | today | planned | closed (see DealNextSteps)</summary>
    string? NextStepState = null);

/// <summary>The deal's earliest open task.</summary>
public record NextStepDto(string TaskId, string Title, DateTime? DueDate);

// RowVersions: optional id -> rowVersion the client last saw. A deal whose version is stale is reported as failed
// (error "record_modified") in the result while the others are still updated.
public record BulkUpdateDealsRequest(List<string> Ids, UpdateDealRequest Patch, Dictionary<string, string>? RowVersions = null);

public record DealTaskSummary(string Id, string Title, string Status, DateTime? DueDate);

public record DealDetailDto(
    string Id,
    string CompanyId,
    string ContactId,
    string ContactName,
    string Title,
    decimal Value,
    string Currency,
    string Stage,
    int Probability,
    DateTime? ExpectedCloseDate,
    string? OwnerId,
    string? OwnerName,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<DealTaskSummary> Tasks,
    bool IsArchived = false,
    string? PipelineId = null,
    string? StageId = null,
    string? StageName = null,
    string? StageType = null,
    string? StageColor = null,
    string? LostReason = null,
    string? RowVersion = null,
    NextStepDto? NextStep = null,
    string? NextStepState = null)
    : DealDto(Id, CompanyId, ContactId, ContactName, Title, Value, Currency, Stage, Probability, ExpectedCloseDate, OwnerId, OwnerName, CreatedAt, UpdatedAt, IsArchived, PipelineId, StageId, StageName, StageType, StageColor, LostReason, RowVersion, NextStep, NextStepState);

public class CreateDealRequestValidator : AbstractValidator<CreateDealRequest>
{
    public CreateDealRequestValidator()
    {
        RuleFor(x => x.ContactId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty();
        RuleFor(x => x.Value).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Probability!.Value).InclusiveBetween(0, 100).When(x => x.Probability is not null);
    }
}

public class UpdateDealRequestValidator : AbstractValidator<UpdateDealRequest>
{
    public UpdateDealRequestValidator()
    {
        RuleFor(x => x.Title).NotEmpty().When(x => x.Title is not null);
        RuleFor(x => x.Value!.Value).GreaterThanOrEqualTo(0).When(x => x.Value is not null);
        RuleFor(x => x.Probability!.Value).InclusiveBetween(0, 100).When(x => x.Probability is not null);
    }
}

public class UpdateDealStageRequestValidator : AbstractValidator<UpdateDealStageRequest>
{
    public UpdateDealStageRequestValidator()
    {
        RuleFor(x => x.Stage).IsInEnum();
        RuleFor(x => x.LostReason).MaximumLength(500);
    }
}

public class BulkUpdateDealsRequestValidator : AbstractValidator<BulkUpdateDealsRequest>
{
    public BulkUpdateDealsRequestValidator()
    {
        RuleFor(x => x.Ids).NotEmpty().Must(ids => ids.Count <= 200).WithMessage("A bulk operation is limited to 200 ids at a time");
        RuleFor(x => x.Patch).SetValidator(new UpdateDealRequestValidator());
    }
}
