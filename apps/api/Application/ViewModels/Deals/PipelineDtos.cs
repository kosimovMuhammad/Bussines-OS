using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Deals;

public record PipelineStageDto(
    string Id,
    string PipelineId,
    string Name,
    int Order,
    int DefaultProbability,
    string Color,
    string Type,
    int DealCount);

public record PipelineDto(
    string Id,
    string Name,
    bool IsDefault,
    int Order,
    IReadOnlyList<PipelineStageDto> Stages);

public record CreatePipelineRequest(string Name, string? CopyStagesFromPipelineId = null);

public record UpdatePipelineRequest(string? Name, bool? IsDefault);

public record CreatePipelineStageRequest(
    string Name,
    PipelineStageType Type = PipelineStageType.Open,
    int DefaultProbability = 0,
    string? Color = null,
    int? Order = null);

public record UpdatePipelineStageRequest(
    string? Name,
    PipelineStageType? Type,
    int? DefaultProbability,
    string? Color);

public record ReorderPipelineStagesRequest(List<string> StageIds);

public record MoveDealRequest(string StageId, string? LostReason = null, string? RowVersion = null);

public record DealStageHistoryDto(
    string Id,
    string DealId,
    string? FromStageId,
    string? FromStageName,
    string ToStageId,
    string ToStageName,
    string? ChangedById,
    string? ChangedByName,
    string? LostReason,
    DateTime ChangedAt);

public class CreatePipelineRequestValidator : AbstractValidator<CreatePipelineRequest>
{
    public CreatePipelineRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
    }
}

public class UpdatePipelineRequestValidator : AbstractValidator<UpdatePipelineRequest>
{
    public UpdatePipelineRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100).When(x => x.Name is not null);
    }
}

public class CreatePipelineStageRequestValidator : AbstractValidator<CreatePipelineStageRequest>
{
    public CreatePipelineStageRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.DefaultProbability).InclusiveBetween(0, 100);
        RuleFor(x => x.Color).Matches("^#[0-9a-fA-F]{6}$").When(x => x.Color is not null);
        RuleFor(x => x.Order!.Value).GreaterThanOrEqualTo(0).When(x => x.Order is not null);
    }
}

public class UpdatePipelineStageRequestValidator : AbstractValidator<UpdatePipelineStageRequest>
{
    public UpdatePipelineStageRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100).When(x => x.Name is not null);
        RuleFor(x => x.Type!.Value).IsInEnum().When(x => x.Type is not null);
        RuleFor(x => x.DefaultProbability!.Value).InclusiveBetween(0, 100).When(x => x.DefaultProbability is not null);
        RuleFor(x => x.Color).Matches("^#[0-9a-fA-F]{6}$").When(x => x.Color is not null);
    }
}

public class ReorderPipelineStagesRequestValidator : AbstractValidator<ReorderPipelineStagesRequest>
{
    public ReorderPipelineStagesRequestValidator()
    {
        RuleFor(x => x.StageIds).NotEmpty();
    }
}

public class MoveDealRequestValidator : AbstractValidator<MoveDealRequest>
{
    public MoveDealRequestValidator()
    {
        RuleFor(x => x.StageId).NotEmpty();
        RuleFor(x => x.LostReason).MaximumLength(500);
    }
}
