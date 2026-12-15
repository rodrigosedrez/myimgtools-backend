using Aplication.DTOs.ProcessedImages;
using Aplication.Interfaces;
using Aplication.Mappings;
using Domain.Entities;
using Domain.Repositories;

namespace Aplication.Services;

public class ProcessedImageService : IProcessedImageService
{
    private readonly IProcessedImageRepository _processedImageRepository;

    public ProcessedImageService(IProcessedImageRepository processedImageRepository)
    {
        _processedImageRepository = processedImageRepository;
    }

    public async Task<ProcessedImageResponse?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var image = await _processedImageRepository.GetByIdAsync(id, cancellationToken);
        return image?.ToResponse();
    }

    public async Task<IReadOnlyList<ProcessedImageResponse>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default)
    {
        var images = await _processedImageRepository.GetByMediaAssetIdAsync(mediaAssetId, cancellationToken);
        return images.Select(x => x.ToResponse()).ToList();
    }

    public async Task<IReadOnlyList<ProcessedImageResponse>> GetByProcessingJobIdAsync(Guid processingJobId, CancellationToken cancellationToken = default)
    {
        var images = await _processedImageRepository.GetByProcessingJobIdAsync(processingJobId, cancellationToken);
        return images.Select(x => x.ToResponse()).ToList();
    }

    public async Task<ProcessedImageResponse> CreateAsync(CreateProcessedImageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = new ProcessedImage(
            request.MediaAssetId,
            request.ProcessingJobId,
            request.Platform,
            request.FileName,
            request.StorageKey,
            request.Format,
            request.Dimensions.ToValueObject(),
            request.FileSizeBytes,
            request.IsThumbnail,
            request.PlatformPresetId,
            request.ThumbnailStorageKey,
            request.ZipArchiveStorageKey);

        await _processedImageRepository.AddAsync(entity, cancellationToken);
        return entity.ToResponse();
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _processedImageRepository.DeleteByIdAsync(id, cancellationToken);
    }
}
