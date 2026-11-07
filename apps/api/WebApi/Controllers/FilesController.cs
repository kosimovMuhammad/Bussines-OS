using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Files;
using BusinessOS.WebApi.Authorization;
using BusinessOS.WebApi.Extensions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BusinessOS.WebApi.Controllers;

[ApiController]
[Route("files")]
[Authorize]
[RequireModule(ModuleName.Files)]
public class FilesController(
    IFilesService filesService,
    IMessageAttachmentService messageAttachments,
    ICurrentUserContext currentUser,
    IValidator<PresignUploadRequest> presignValidator,
    IValidator<ConfirmFileRequest> confirmValidator,
    IValidator<RestoreFileVersionRequest> restoreVersionValidator) : ControllerBase
{
    [HttpPost("presign")]
    [ProducesResponseType<PresignUploadResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Presign(PresignUploadRequest request, CancellationToken ct)
    {
        await presignValidator.ValidateAndThrowAppAsync(request, ct);
        if (request.Purpose == FilePurposes.MessageAttachment)
        {
            return Ok(await messageAttachments.PresignAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
        }

        return Ok(await filesService.PresignAsync(currentUser.CompanyId!, request, ct));
    }

    [HttpPost]
    [ProducesResponseType<PendingAttachmentDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Confirm(ConfirmFileRequest request, CancellationToken ct)
    {
        await confirmValidator.ValidateAndThrowAppAsync(request, ct);
        if (request.Purpose == FilePurposes.MessageAttachment)
        {
            return Ok(await messageAttachments.ConfirmAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
        }

        return Ok(await filesService.ConfirmAsync(currentUser.CompanyId!, currentUser.UserId!, request, ct));
    }

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<FileAssetDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List([FromQuery] QueryFilesRequest query, CancellationToken ct) =>
        Ok(await filesService.ListAsync(currentUser.CompanyId!, currentUser.UserId!, currentUser.Role!.Value, query, ct));

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await filesService.RemoveAsync(currentUser.CompanyId!, id, ct);
        return NoContent();
    }

    [HttpGet("{id}/versions")]
    [ProducesResponseType<IReadOnlyList<FileVersionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListVersions(string id, CancellationToken ct) =>
        Ok(await filesService.ListVersionsAsync(currentUser.CompanyId!, id, ct));

    [HttpPost("{id}/restore-version")]
    [RequireAction(PermissionAction.Update)]
    [ProducesResponseType<FileAssetDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RestoreVersion(string id, RestoreFileVersionRequest request, CancellationToken ct)
    {
        await restoreVersionValidator.ValidateAndThrowAppAsync(request, ct);
        return Ok(await filesService.RestoreVersionAsync(currentUser.CompanyId!, id, request.VersionId, currentUser.UserId!, ct));
    }
}
