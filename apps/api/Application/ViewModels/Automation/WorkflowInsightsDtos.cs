using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Automation;

// GET /workflows/overview: the automation page in one call - the headline numbers and every workflow
// with what it reacts to, how many conditions/actions it has and how its runs went.
public record WorkflowOverviewStatsDto(
    int Active, int Total, int Runs7d, int RunsPrev7d, double? SuccessRate, int Errors7d, int WorkflowsWithErrors);

public record WorkflowOverviewItemDto(
    string Id, string Name, string? Description, bool IsActive,
    string CreatedBy, string? CreatedByName, DateTime CreatedAt, DateTime UpdatedAt,
    WorkflowTriggerType? TriggerType, string? EntityType, string? CronExpression, DateTime? NextRunAtUtc,
    int ConditionCount, IReadOnlyList<WorkflowActionType> ActionTypes,
    int RunCount, int Runs7d, int Failed7d, DateTime? LastRunAt, ExecutionStatus? LastStatus);

public record WorkflowOverviewDto(WorkflowOverviewStatsDto Stats, IReadOnlyList<WorkflowOverviewItemDto> Items);

// POST /workflows/{id}/test: a dry run against the newest record of the trigger's type. Nothing is sent
// or changed. Problem codes: no_contact, needs_record, missing_user, missing_field.
public record WorkflowTestActionDto(WorkflowActionType Type, string? Summary, string? Problem);

public record WorkflowTestResultDto(
    string? EntityType, string? RecordId, string? RecordLabel, bool ConditionsPassed, IReadOnlyList<WorkflowTestActionDto> Actions);

// POST /workflows/ai-draft: the model turns a plain-language description into a workflow draft
// (not saved - the editor shows it for review).
public record WorkflowAiDraftRequest(string Prompt);

public class WorkflowAiDraftRequestValidator : AbstractValidator<WorkflowAiDraftRequest>
{
    public WorkflowAiDraftRequestValidator() => RuleFor(x => x.Prompt).NotEmpty().MaximumLength(1000);
}
