using Domain.Entities;

namespace Domain.Repositories;

public interface IMediaAssetRepository : IRepository<MediaAsset>
{
    Task<IReadOnlyList<MediaAsset>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<MediaAsset?> GetWithProcessedImagesAsync(Guid id, CancellationToken cancellationToken = default);
}
