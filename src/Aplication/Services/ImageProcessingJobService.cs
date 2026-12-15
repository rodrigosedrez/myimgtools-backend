using Aplication.DTOs.ImageProcessingJobs;
using Aplication.Interfaces;
using Aplication.Mappings;
using Domain.Entities;
using Domain.Repositories;

namespace Aplication.Services;

public class ImageProcessingJobService : IImageProcessingJobService
{
    private readonly IImageProcessingJobRepository _jobRepository;
    private readonly IMediaAssetRepository _mediaAssetRepository;
    private readonly IPlatformPresetRepository _presetRepository;

    public ImageProcessingJobService(
        IImageProcessingJobRepository jobRepository,
        IMediaAssetRepository mediaAssetRepository,
        IPlatformPresetRepository presetRepository)
    {
        _jobRepository = jobRepository;
        _mediaAssetRepository = mediaAssetRepository;
        _presetRepository = presetRepository;
    }

    public async Task<ImageProcessingJobResponse?> GetByIdAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var job = await _jobRepository.GetWithResultsAsync(id, cancellationToken);
        if (job is null || job.OwnerId != ownerId)
            return null;

        return job.ToResponse();
    }

    public async Task<IReadOnlyList<ImageProcessingJobResponse>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        var jobs = await _jobRepository.GetByOwnerIdAsync(ownerId, cancellationToken);
        return jobs.Select(x => x.ToResponse()).ToList();
    }

    public async Task<IReadOnlyList<ImageProcessingJobResponse>> GetByMediaAssetIdAsync(Guid mediaAssetId, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var jobs = await _jobRepository.GetByMediaAssetIdAsync(mediaAssetId, cancellationToken);
        return jobs.Where(x => x.OwnerId == ownerId).Select(x => x.ToResponse()).ToList();
    }

    public async Task<ImageProcessingJobResponse> CreateAsync(Guid ownerId, CreateImageProcessingJobRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var asset = await _mediaAssetRepository.GetByIdAsync(request.MediaAssetId, cancellationToken);
        if (asset is null || asset.OwnerId != ownerId)
            throw new InvalidOperationException("Media asset not found for the authenticated owner.");

        IReadOnlyList<PlatformPreset> resolvedPresets = [];
        if (request.TargetPresetIds is { Count: > 0 })
        {
            resolvedPresets = await _presetRepository.GetByIdsAsync(request.TargetPresetIds, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(request.TargetPortalName))
        {
            resolvedPresets = await _presetRepository.GetByPortalNameAsync(request.TargetPortalName, cancellationToken);
        }
        else if (request.TargetPlatform.HasValue)
        {
            resolvedPresets = await _presetRepository.GetByPlatformAsync(request.TargetPlatform.Value, cancellationToken);
        }

        var presetIds = resolvedPresets.Select(p => p.Id).ToList();
        var imageTypes = resolvedPresets.Select(p => p.ImageType).Distinct().ToList();

        var entity = new ImageProcessingJob(
            ownerId,
            request.MediaAssetId,
            request.CropMode,
            request.CustomCropArea?.ToValueObject(),
            request.VideoTimestampSeconds,
            request.TargetPlatform ?? resolvedPresets.FirstOrDefault()?.Platform,
            request.TargetPortalName ?? resolvedPresets.FirstOrDefault()?.PortalName,
            presetIds,
            imageTypes);

        await _jobRepository.AddAsync(entity, cancellationToken);
        return entity.ToResponse();
    }

    public async Task<ImageProcessingJobResponse?> StartProcessingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _jobRepository.GetByIdAsync(id, cancellationToken);
        if (job is null)
            return null;

        job.StartProcessing();
        await _jobRepository.UpdateAsync(job, cancellationToken);
        return job.ToResponse();
    }

    public async Task<ImageProcessingJobResponse?> CompleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _jobRepository.GetWithResultsAsync(id, cancellationToken);
        if (job is null)
            return null;

        job.MarkAsCompleted();
        await _jobRepository.UpdateAsync(job, cancellationToken);
        return job.ToResponse();
    }

    public async Task<ImageProcessingJobResponse?> FailAsync(Guid id, FailImageProcessingJobRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var job = await _jobRepository.GetByIdAsync(id, cancellationToken);
        if (job is null)
            return null;

        job.MarkAsFailed(request.ErrorMessage);
        await _jobRepository.UpdateAsync(job, cancellationToken);
        return job.ToResponse();
    }

    public async Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var job = await _jobRepository.GetByIdAsync(id, cancellationToken);
        if (job is null || job.OwnerId != ownerId)
            return false;

        await _jobRepository.DeleteAsync(job, cancellationToken);
        return true;
    }
}
