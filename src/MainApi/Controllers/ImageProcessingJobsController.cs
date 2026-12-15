using Aplication.DTOs.ImageProcessingJobs;
using Aplication.Interfaces;
using MainApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[Route("api/v1/image-processing-jobs")]
[Route("api/image-processing-jobs")]
public class ImageProcessingJobsController : ApiControllerBase
{
    private readonly IImageProcessingJobService _jobService;

    public ImageProcessingJobsController(IImageProcessingJobService jobService)
    {
        _jobService = jobService;
    }

    [HttpGet]
    [Authorize(Policy = OAuth2Scopes.JobsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<ImageProcessingJobResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ImageProcessingJobResponse>>> GetAll(CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var items = await _jobService.GetByOwnerIdAsync(ownerId, cancellationToken);
        return Ok(items);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.JobsRead)]
    [ProducesResponseType(typeof(ImageProcessingJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ImageProcessingJobResponse>> GetById(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var item = await _jobService.GetByIdAsync(id, ownerId, cancellationToken);
        if (item is null)
            return NotFound();

        return Ok(item);
    }

    [HttpGet("media-asset/{mediaAssetId:guid}")]
    [Authorize(Policy = OAuth2Scopes.JobsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<ImageProcessingJobResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ImageProcessingJobResponse>>> GetByMediaAsset(
        Guid mediaAssetId,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var items = await _jobService.GetByMediaAssetIdAsync(mediaAssetId, ownerId, cancellationToken);
        return Ok(items);
    }

    [HttpPost]
    [Authorize(Policy = OAuth2Scopes.JobsWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ImageProcessingJobResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ImageProcessingJobResponse>> Create(
        [FromBody] CreateImageProcessingJobRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var created = await _jobService.CreateAsync(ownerId, request, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPatch("{id:guid}/start")]
    [Authorize(Policy = OAuth2Scopes.JobsWrite)]
    [ProducesResponseType(typeof(ImageProcessingJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ImageProcessingJobResponse>> Start(Guid id, CancellationToken cancellationToken)
    {
        var updated = await _jobService.StartProcessingAsync(id, cancellationToken);
        if (updated is null)
            return NotFound();

        return Ok(updated);
    }

    [HttpPatch("{id:guid}/complete")]
    [Authorize(Policy = OAuth2Scopes.JobsWrite)]
    [ProducesResponseType(typeof(ImageProcessingJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ImageProcessingJobResponse>> Complete(Guid id, CancellationToken cancellationToken)
    {
        var updated = await _jobService.CompleteAsync(id, cancellationToken);
        if (updated is null)
            return NotFound();

        return Ok(updated);
    }

    [HttpPatch("{id:guid}/fail")]
    [Authorize(Policy = OAuth2Scopes.JobsWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ImageProcessingJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ImageProcessingJobResponse>> Fail(
        Guid id,
        [FromBody] FailImageProcessingJobRequest request,
        CancellationToken cancellationToken)
    {
        var updated = await _jobService.FailAsync(id, request, cancellationToken);
        if (updated is null)
            return NotFound();

        return Ok(updated);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.JobsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var deleted = await _jobService.DeleteAsync(id, ownerId, cancellationToken);
        if (!deleted)
            return NotFound();

        return NoContent();
    }
}
