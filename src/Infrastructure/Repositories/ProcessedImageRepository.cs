using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class ProcessedImageRepository : RepositoryBase<ProcessedImage>, IProcessedImageRepository
{
    public ProcessedImageRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<ProcessedImage>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.MediaAssetId == mediaAssetId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProcessedImage>> GetByProcessingJobIdAsync(Guid processingJobId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.ProcessingJobId == processingJobId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }
}
