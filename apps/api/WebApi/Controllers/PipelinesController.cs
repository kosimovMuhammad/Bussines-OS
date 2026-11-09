using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Enums;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

// Sales pipelines and their stages. Anyone who can use Deals can read them; changing the
// structure is limited to Owner, Admin and Manager.
[ApiController]
[Route("pipelines")]
[Authorize]
[RequireModule(ModuleName.Deals)]
public class PipelinesController(
    IPipelinesService pipelines,
    ICurrentUserContext currentUser,
    IValidator<CreatePipelineRequest> createValidator,
    IValidator<UpdatePipelineRequest> updateValidator,
    IValidator<CreatePipelineStageRequest> createStageValidator,
    IValidator<UpdatePipelineStageRequest> updateStageValidator,
    IValidator<ReorderPipelineStagesRequest> reorderValidator) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PipelineDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await pipelines.ListAsync(currentUser.CompanyId!, ct));

    [HttpPost]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Create(CreatePipelineRequest request, CancellationToken ct)
    {
        EnsureCanManage();
        await createValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await pipelines.CreateAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPatch("{id}")]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Update(string id, UpdatePipelineRequest request, CancellationToken ct)
    {
        EnsureCanManage();
        await updateValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await pipelines.UpdateAsync(currentUser.CompanyId!, id, request, ct));
    }

    // Returns 409 while deals remain unless moveDealsToStageId names a stage of ANOTHER pipeline.
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(string id, [FromQuery] string? moveDealsToStageId, CancellationToken ct)
    {
        EnsureCanManage();
        await pipelines.DeleteAsync(currentUser.CompanyId!, id, moveDealsToStageId, ct);
        return NoContent();
    }

    [HttpPost("{id}/stages")]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CreateStage(string id, CreatePipelineStageRequest request, CancellationToken ct)
    {
        EnsureCanManage();
        await createStageValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await pipelines.CreateStageAsync(currentUser.CompanyId!, id, request, ct));
    }

    [HttpPatch("{id}/stages/{stageId}")]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateStage(string id, string stageId, UpdatePipelineStageRequest request, CancellationToken ct)
    {
        EnsureCanManage();
        await updateStageValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await pipelines.UpdateStageAsync(currentUser.CompanyId!, id, stageId, request, ct));
    }

    // Returns 409 while deals remain unless moveDealsToStageId names another stage of the same pipeline.
    [HttpDelete("{id}/stages/{stageId}")]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> DeleteStage(string id, string stageId, [FromQuery] string? moveDealsToStageId, CancellationToken ct)
    {
        EnsureCanManage();
        return Ok(await pipelines.DeleteStageAsync(currentUser.CompanyId!, id, stageId, moveDealsToStageId, ct));
    }

    [HttpPost("{id}/stages/reorder")]
    [ProducesResponseType<PipelineDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ReorderStages(string id, ReorderPipelineStagesRequest request, CancellationToken ct)
    {
        EnsureCanManage();
        await reorderValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await pipelines.ReorderStagesAsync(currentUser.CompanyId!, id, request, ct));
    }

    private void EnsureCanManage()
    {
        if (currentUser.Role is not (Role.Owner or Role.Admin or Role.Manager))
        {
            throw new ForbiddenException("Only an Owner, Admin or Manager can change sales pipelines");
        }
    }
}
