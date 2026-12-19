using Aplication.Caching;
using Aplication.DTOs.PlatformPresets;
using Aplication.Interfaces;
using Domain.Enums;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[Route("api/v1/platform-presets")]
[Route("api/platform-presets")]
public class PlatformPresetsController : ApiControllerBase
{
    private readonly IPlatformPresetService _platformPresetService;
    private readonly IRedisCacheService? _cache;

    public PlatformPresetsController(
        IPlatformPresetService platformPresetService,
        IRedisCacheService? cache = null)
    {
        _platformPresetService = platformPresetService;
        _cache = cache;
    }

    [HttpGet]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformPresetResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PlatformPresetResponse>>> GetAvailable(CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var cacheKey = $"presets:owner:{ownerId}";
        if (_cache is not null)
        {
            var cached = await _cache.GetAsync<List<PlatformPresetResponse>>(cacheKey, cancellationToken);
            if (cached is not null)
            {
                Response.Headers["X-Cache"] = "HIT (Redis)";
                return Ok(cached);
            }
        }

        var items = await _platformPresetService.GetAvailableForOwnerAsync(ownerId, cancellationToken);
        if (_cache is not null)
        {
            await _cache.SetAsync(cacheKey, items, TimeSpan.FromMinutes(5), cancellationToken);
            Response.Headers["X-Cache"] = "MISS";
        }
        return Ok(items);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(typeof(PlatformPresetResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PlatformPresetResponse>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var item = await _platformPresetService.GetByIdAsync(id, cancellationToken);
        if (item is null)
            return NotFound();

        return Ok(item);
    }

    [HttpGet("platform/{platform}")]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformPresetResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PlatformPresetResponse>>> GetByPlatform(
        EcommercePlatform platform,
        CancellationToken cancellationToken)
    {
        var items = await _platformPresetService.GetByPlatformAsync(platform, cancellationToken);
        return Ok(items);
    }

    [HttpGet("type/{imageType}")]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformPresetResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PlatformPresetResponse>>> GetByImageType(
        PresetImageType imageType,
        CancellationToken cancellationToken)
    {
        var items = await _platformPresetService.GetByImageTypeAsync(imageType, cancellationToken);
        return Ok(items);
    }

    [HttpGet("portal/{portalName}")]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<PlatformPresetResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PlatformPresetResponse>>> GetByPortalName(
        string portalName,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"presets:portal:{portalName.Trim().ToLowerInvariant()}";
        if (_cache is not null)
        {
            var cached = await _cache.GetAsync<List<PlatformPresetResponse>>(cacheKey, cancellationToken);
            if (cached is not null)
            {
                Response.Headers["X-Cache"] = "HIT (Redis)";
                return Ok(cached);
            }
        }

        var items = await _platformPresetService.GetByPortalNameAsync(portalName, cancellationToken);
        if (_cache is not null)
        {
            await _cache.SetAsync(cacheKey, items, TimeSpan.FromMinutes(5), cancellationToken);
            Response.Headers["X-Cache"] = "MISS";
        }
        return Ok(items);
    }

    private static readonly SemaphoreSlim AutoSyncLock = new(1, 1);
    private static DateTime _lastAutoSyncAttemptUtc = DateTime.MinValue;

    [HttpGet("summary")]
    [Authorize(Policy = OAuth2Scopes.PresetsRead)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSummaryByPlatform(
        [FromServices] IPresetsCatalogBridgeClient? catalogBridge = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var presets = await _platformPresetService.GetAvailableForOwnerAsync(ownerId, cancellationToken);

        // Se o banco ainda não tiver presets, tenta até 3x via PresetsCatalogApi (com proteção anti-loop/cooldown de 2 min)
        if (presets.Count == 0 && catalogBridge is not null && DateTime.UtcNow - _lastAutoSyncAttemptUtc > TimeSpan.FromMinutes(2))
        {
            if (await AutoSyncLock.WaitAsync(0, cancellationToken))
            {
                try
                {
                    _lastAutoSyncAttemptUtc = DateTime.UtcNow;
                    var authHeader = Request.Headers.Authorization.ToString();
                    var bearerToken = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? authHeader["Bearer ".Length..].Trim()
                        : string.Empty;

                    var syncResult = await catalogBridge.TriggerCatalogSyncAsync(bearerToken, null, cancellationToken);
                    if (syncResult.Succeeded)
                    {
                        if (_cache is not null)
                            await _cache.RemoveByPrefixAsync("presets:", cancellationToken);
                        presets = await _platformPresetService.GetAvailableForOwnerAsync(ownerId, cancellationToken);
                    }
                }
                catch
                {
                    // Retorna lista vazia com segurança sem entrar em loop
                }
                finally
                {
                    AutoSyncLock.Release();
                }
            }
        }

        var byPlatform = presets
            .GroupBy(p => new { p.Platform, p.PortalName })
            .Select(g => new
            {
                platform = g.Key.Platform,
                portalName = g.Key.PortalName,
                count = g.Count(),
                imageTypes = g.Select(x => x.ImageType).Distinct().ToArray()
            })
            .OrderBy(x => x.portalName)
            .ToArray();

        return Ok(new
        {
            totalPresets = presets.Count,
            totalPlatforms = byPlatform.Length,
            platforms = byPlatform
        });
    }

    [HttpPost("sync-from-catalog")]
    [Authorize(Policy = OAuth2Scopes.PresetsWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> SyncFromCatalog(
        [FromServices] IPresetsCatalogBridgeClient catalogBridge,
        [FromQuery] Guid? portalId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var authHeader = Request.Headers.Authorization.ToString();
        var bearerToken = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader["Bearer ".Length..].Trim()
            : string.Empty;

        var syncResult = await catalogBridge.TriggerCatalogSyncAsync(bearerToken, portalId, cancellationToken);
        if (!syncResult.Succeeded)
        {
            return StatusCode(syncResult.StatusCode, new
            {
                message = syncResult.ErrorMessage
            });
        }

        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", cancellationToken);

        var updatedPresets = await _platformPresetService.GetAvailableForOwnerAsync(ownerId, cancellationToken);

        return Ok(new
        {
            catalogReport = syncResult.Report,
            totalPresetsInDatabase = updatedPresets.Count,
            presets = updatedPresets
        });
    }

    [HttpPost]
    [Authorize(Policy = OAuth2Scopes.PresetsWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(PlatformPresetResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PlatformPresetResponse>> Create(
        [FromBody] CreatePlatformPresetRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var created = await _platformPresetService.CreateAsync(ownerId, request, cancellationToken);
        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.PresetsWrite)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(PlatformPresetResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PlatformPresetResponse>> Update(
        Guid id,
        [FromBody] UpdatePlatformPresetRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var updated = await _platformPresetService.UpdateAsync(id, ownerId, request, cancellationToken);
        if (updated is null)
            return NotFound();

        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", cancellationToken);
        return Ok(updated);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = OAuth2Scopes.PresetsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetAuthenticatedOwnerId(out var ownerId))
            return UnauthorizedOwnerResult();

        var deleted = await _platformPresetService.DeleteAsync(id, ownerId, cancellationToken);
        if (!deleted)
            return NotFound();

        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", cancellationToken);
        return NoContent();
    }
}
