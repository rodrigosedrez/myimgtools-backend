using Aplication.DTOs.ProcessedImages;
using Aplication.Interfaces;
using MainApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[Route("api/v1/processed-images")]
[Route("api/processed-images")]
public class ProcessedImagesController : ApiControllerBase
{
    private readonly IProcessedImageService _processedImageService;

    public ProcessedImagesController(IProcessedImageService processedImageService)
    {
        _processedImageService = processedImageService;
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.ImagesRead)]
    [ProducesResponseType(typeof(ProcessedImageResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProcessedImageResponse>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var item = await _processedImageService.GetByIdAsync(id, cancellationToken);
        if (item is null)
            return NotFound();

        return Ok(item);
    }

    [HttpGet("media-asset/{mediaAssetId:guid}")]
    [Authorize(Policy = OAuth2Scopes.ImagesRead)]
    [ProducesResponseType(typeof(IReadOnlyList<ProcessedImageResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ProcessedImageResponse>>> GetByMediaAsset(
        Guid mediaAssetId,
        CancellationToken cancellationToken)
    {
        var items = await _processedImageService.GetByMediaAssetIdAsync(mediaAssetId, cancellationToken);
        return Ok(items);
    }

    [HttpGet("job/{processingJobId:guid}")]
    [Authorize(Policy = OAuth2Scopes.ImagesRead)]
    [ProducesResponseType(typeof(IReadOnlyList<ProcessedImageResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ProcessedImageResponse>>> GetByProcessingJob(
        Guid processingJobId,
        CancellationToken cancellationToken)
    {
        var items = await _processedImageService.GetByProcessingJobIdAsync(processingJobId, cancellationToken);
        return Ok(items);
    }

    [HttpPost]
    [Authorize(Policy = OAuth2Scopes.ImagesWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ProcessedImageResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ProcessedImageResponse>> Create(
        [FromBody] CreateProcessedImageRequest request,
        CancellationToken cancellationToken)
    {
        var created = await _processedImageService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.ImagesWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await _processedImageService.DeleteAsync(id, cancellationToken);
        if (!deleted)
            return NotFound();

        return NoContent();
    }
}
