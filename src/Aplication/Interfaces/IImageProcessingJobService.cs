using Aplication.DTOs.ImageProcessingJobs;

namespace Aplication.Interfaces;

public interface IImageProcessingJobService
{
    Task<ImageProcessingJobResponse?> GetByIdAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImageProcessingJobResponse>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImageProcessingJobResponse>> GetByMediaAssetIdAsync(Guid mediaAssetId, Guid ownerId, CancellationToken cancellationToken = default);
    Task<ImageProcessingJobResponse> CreateAsync(Guid ownerId, CreateImageProcessingJobRequest request, CancellationToken cancellationToken = default);
    Task<ImageProcessingJobResponse?> StartProcessingAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ImageProcessingJobResponse?> CompleteAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ImageProcessingJobResponse?> FailAsync(Guid id, FailImageProcessingJobRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default);
}
