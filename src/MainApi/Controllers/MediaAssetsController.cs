using Aplication.DTOs.MediaAssets;
using Aplication.Interfaces;
using MainApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[Route("api/v1/media-assets")]
[Route("api/media-assets")]
public class MediaAssetsController : ApiControllerBase
{
    private readonly IMediaAssetService _mediaAssetService;

    public MediaAssetsController(IMediaAssetService mediaAssetService)
    {
        _mediaAssetService = mediaAssetService;
    }

    [HttpGet]
    [Authorize(Policy = OAuth2Scopes.MediaRead)]
    [ProducesResponseType(typeof(IReadOnlyList<MediaAssetResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MediaAssetResponse>>> GetAll(CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var items = await _mediaAssetService.GetByOwnerIdAsync(ownerId, cancellationToken);
        return Ok(items);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.MediaRead)]
    [ProducesResponseType(typeof(MediaAssetResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MediaAssetResponse>> GetById(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var item = await _mediaAssetService.GetByIdAsync(id, ownerId, cancellationToken);
        if (item is null)
            return NotFound();

        return Ok(item);
    }

    [HttpPost]
    [Authorize(Policy = OAuth2Scopes.MediaWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(MediaAssetResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<MediaAssetResponse>> Create(
        [FromBody] CreateMediaAssetRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var created = await _mediaAssetService.CreateAsync(ownerId, request, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPatch("{id:guid}/metadata")]
    [Authorize(Policy = OAuth2Scopes.MediaWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(MediaAssetResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MediaAssetResponse>> UpdateMetadata(
        Guid id,
        [FromBody] UpdateMediaAssetMetadataRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var updated = await _mediaAssetService.UpdateMetadataAsync(id, ownerId, request, cancellationToken);
        if (updated is null)
            return NotFound();

        return Ok(updated);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.MediaWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var deleted = await _mediaAssetService.DeleteAsync(id, ownerId, cancellationToken);
        if (!deleted)
            return NotFound();

        return NoContent();
    }
}
