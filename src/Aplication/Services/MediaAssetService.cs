using Aplication.DTOs.MediaAssets;
using Aplication.Interfaces;
using Aplication.Mappings;
using Domain.Entities;
using Domain.Repositories;

namespace Aplication.Services;

public class MediaAssetService : IMediaAssetService
{
    private readonly IMediaAssetRepository _mediaAssetRepository;

    public MediaAssetService(IMediaAssetRepository mediaAssetRepository)
    {
        _mediaAssetRepository = mediaAssetRepository;
    }

    public async Task<MediaAssetResponse?> GetByIdAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var asset = await _mediaAssetRepository.GetWithProcessedImagesAsync(id, cancellationToken);
        if (asset is null || asset.OwnerId != ownerId)
            return null;

        return asset.ToResponse();
    }

    public async Task<IReadOnlyList<MediaAssetResponse>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        var assets = await _mediaAssetRepository.GetByOwnerIdAsync(ownerId, cancellationToken);
        return assets.Select(x => x.ToResponse()).ToList();
    }

    public async Task<MediaAssetResponse> CreateAsync(Guid ownerId, CreateMediaAssetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = new MediaAsset(
            ownerId,
            request.OriginalFileName,
            request.StorageKey,
            request.ContentType,
            request.MediaType,
            request.FileSizeBytes,
            request.Dimensions?.ToValueObject(),
            request.DurationSeconds);

        await _mediaAssetRepository.AddAsync(entity, cancellationToken);
        return entity.ToResponse();
    }

    public async Task<MediaAssetResponse?> UpdateMetadataAsync(
        Guid id,
        Guid ownerId,
        UpdateMediaAssetMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var asset = await _mediaAssetRepository.GetByIdAsync(id, cancellationToken);
        if (asset is null || asset.OwnerId != ownerId)
            return null;

        asset.UpdateMediaMetadata(request.Dimensions.ToValueObject(), request.DurationSeconds);
        await _mediaAssetRepository.UpdateAsync(asset, cancellationToken);
        return asset.ToResponse();
    }

    public async Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var asset = await _mediaAssetRepository.GetByIdAsync(id, cancellationToken);
        if (asset is null || asset.OwnerId != ownerId)
            return false;

        await _mediaAssetRepository.DeleteAsync(asset, cancellationToken);
        return true;
    }
}
