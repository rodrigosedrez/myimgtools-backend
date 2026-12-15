using Domain.Entities;

namespace Domain.Repositories;

public interface IImageProcessingJobRepository : IRepository<ImageProcessingJob>
{
    Task<IReadOnlyList<ImageProcessingJob>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImageProcessingJob>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default);
    Task<ImageProcessingJob?> GetWithResultsAsync(Guid id, CancellationToken cancellationToken = default);
}
