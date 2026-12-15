using Aplication.DTOs.PlatformPresets;
using Aplication.Interfaces;
using Aplication.Mappings;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;

namespace Aplication.Services;

public class PlatformPresetService : IPlatformPresetService
{
    private readonly IPlatformPresetRepository _presetRepository;

    public PlatformPresetService(IPlatformPresetRepository presetRepository)
    {
        _presetRepository = presetRepository;
    }

    public async Task<PlatformPresetResponse?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var preset = await _presetRepository.GetByIdAsync(id, cancellationToken);
        return preset?.ToResponse();
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetByPlatformAsync(EcommercePlatform platform, CancellationToken cancellationToken = default)
    {
        var presets = await _presetRepository.GetByPlatformAsync(platform, cancellationToken);
        return presets.Select(x => x.ToResponse()).ToList();
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetByImageTypeAsync(PresetImageType imageType, CancellationToken cancellationToken = default)
    {
        var presets = await _presetRepository.GetByImageTypeAsync(imageType, cancellationToken);
        return presets.Select(x => x.ToResponse()).ToList();
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetByPortalNameAsync(string portalName, CancellationToken cancellationToken = default)
    {
        var presets = await _presetRepository.GetByPortalNameAsync(portalName, cancellationToken);
        return presets.Select(x => x.ToResponse()).ToList();
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetAvailableForOwnerAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        var presets = await _presetRepository.GetAvailableForOwnerAsync(ownerId, cancellationToken);
        return presets.Select(x => x.ToResponse()).ToList();
    }

    public async Task<PlatformPresetResponse> CreateAsync(Guid? ownerId, CreatePlatformPresetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = new PlatformPreset(
            request.Name,
            request.Platform,
            request.TargetDimensions.ToValueObject(),
            request.OutputFormat,
            request.Quality,
            request.MaxFileSizeBytes,
            request.BackgroundColorHex,
            request.IsSystemDefault,
            ownerId,
            request.ImageType,
            request.PortalName,
            request.PortalUrl,
            request.FormattingDescription,
            request.SourceUrl);

        await _presetRepository.AddAsync(entity, cancellationToken);
        return entity.ToResponse();
    }

    public async Task<PlatformPresetResponse?> UpdateAsync(
        Guid id,
        Guid ownerId,
        UpdatePlatformPresetRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var preset = await _presetRepository.GetByIdAsync(id, cancellationToken);
        if (preset is null || preset.IsSystemDefault || preset.OwnerId != ownerId)
            return null;

        preset.UpdateConfiguration(
            request.Name,
            request.TargetDimensions.ToValueObject(),
            request.OutputFormat,
            request.Quality,
            request.MaxFileSizeBytes,
            request.BackgroundColorHex,
            request.ImageType,
            request.PortalName,
            request.PortalUrl,
            request.FormattingDescription,
            request.SourceUrl);

        await _presetRepository.UpdateAsync(preset, cancellationToken);
        return preset.ToResponse();
    }

    public async Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var preset = await _presetRepository.GetByIdAsync(id, cancellationToken);
        if (preset is null || preset.IsSystemDefault || preset.OwnerId != ownerId)
            return false;

        await _presetRepository.DeleteAsync(preset, cancellationToken);
        return true;
    }
}
