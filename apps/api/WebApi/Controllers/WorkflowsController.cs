using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Automation;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using BusinessOS.Application.ViewModels;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("workflows")]
[Authorize]
[RequireModule(ModuleName.Automation)]
public class WorkflowsController(
    IWorkflowService workflowService,
    ICurrentUserContext currentUser,
    IValidator<CreateWorkflowRequest> createValidator,
    IValidator<UpdateWorkflowRequest> updateValidator,
    WorkflowInsightsService insights,
    StageRobotsService stageRobots,
    IValidator<WorkflowAiDraftRequest> aiDraftValidator) : ControllerBase
{
    // The automation page in one call: headline numbers + every workflow with its run stats.
    [HttpGet("overview")]
    [ProducesResponseType<WorkflowOverviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Overview(CancellationToken ct) =>
        Ok(await insights.OverviewAsync(currentUser.CompanyId!, ct));

    // Dry run against the newest record of the trigger's type: shows what would happen, sends nothing.
    [HttpPost("{id}/test")]
    [ProducesResponseType<WorkflowTestResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Test(string id, CancellationToken ct) =>
        Ok(await insights.TestAsync(currentUser.CompanyId!, id, ct));

    // "AI helper": a plain-language description -> an unsaved workflow draft for the editor.
    [HttpPost("ai-draft")]
    [ProducesResponseType<CreateWorkflowRequest>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AiDraft(WorkflowAiDraftRequest request, CancellationToken ct)
    {
        await aiDraftValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await insights.DraftAsync(currentUser.CompanyId!, request, ct));
    }

    // Stage robots of one pipeline: workflows that run when a deal enters one of its stages.
    [HttpGet("stage-robots")]
    [ProducesResponseType<IReadOnlyList<StageRobotDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> StageRobots([FromQuery] string pipelineId, CancellationToken ct) =>
        Ok(await stageRobots.ListAsync(currentUser.CompanyId!, pipelineId, ct));

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<WorkflowDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await workflowService.ListAsync(currentUser.CompanyId!, ct));

    [HttpGet("{id}")]
    [ProducesResponseType<WorkflowDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string id, CancellationToken ct) =>
        Ok(await workflowService.GetAsync(currentUser.CompanyId!, id, ct));

    [HttpPost]
    [ProducesResponseType<WorkflowDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreateWorkflowRequest request, CancellationToken ct)
    {
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await workflowService.CreateAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    [HttpPut("{id}")]
    [ProducesResponseType<WorkflowDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdateWorkflowRequest request, CancellationToken ct)
    {
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await workflowService.UpdateAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await workflowService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpPatch("{id}/toggle")]
    [ProducesResponseType<WorkflowDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Toggle(string id, CancellationToken ct) =>
        Ok(await workflowService.ToggleAsync(currentUser.CompanyId!, id, ct));

    [HttpGet("{id}/executions")]
    [ProducesResponseType<PagedResult<WorkflowExecutionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListExecutions(string id, [FromQuery] QueryWorkflowExecutionsRequest query, CancellationToken ct) =>
        Ok(await workflowService.ListExecutionsAsync(currentUser.CompanyId!, id, query, ct));

    [HttpGet("{id}/executions/{executionId}")]
    [ProducesResponseType<WorkflowExecutionDetailDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetExecution(string id, string executionId, CancellationToken ct) =>
        Ok(await workflowService.GetExecutionAsync(currentUser.CompanyId!, id, executionId, ct));
}
