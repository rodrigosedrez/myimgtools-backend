using Aplication.DTOs.ProcessedImages;

namespace Aplication.Interfaces;

public interface IProcessedImageService
{
    Task<ProcessedImageResponse?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProcessedImageResponse>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProcessedImageResponse>> GetByProcessingJobIdAsync(Guid processingJobId, CancellationToken cancellationToken = default);
    Task<ProcessedImageResponse> CreateAsync(CreateProcessedImageRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
