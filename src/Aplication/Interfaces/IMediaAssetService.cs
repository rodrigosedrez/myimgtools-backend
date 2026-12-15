using Aplication.DTOs.MediaAssets;

namespace Aplication.Interfaces;

public interface IMediaAssetService
{
    Task<MediaAssetResponse?> GetByIdAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaAssetResponse>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<MediaAssetResponse> CreateAsync(Guid ownerId, CreateMediaAssetRequest request, CancellationToken cancellationToken = default);
    Task<MediaAssetResponse?> UpdateMetadataAsync(Guid id, Guid ownerId, UpdateMediaAssetMetadataRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default);
}
