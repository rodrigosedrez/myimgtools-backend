using Domain.Entities;

namespace Domain.Repositories;

public interface IProcessedImageRepository : IRepository<ProcessedImage>
{
    Task<IReadOnlyList<ProcessedImage>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProcessedImage>> GetByProcessingJobIdAsync(Guid processingJobId, CancellationToken cancellationToken = default);
}
