using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class ImageProcessingJobRepository : RepositoryBase<ImageProcessingJob>, IImageProcessingJobRepository
{
    public ImageProcessingJobRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<ImageProcessingJob>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.OwnerId == ownerId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ImageProcessingJob>> GetByMediaAssetIdAsync(Guid mediaAssetId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.MediaAssetId == mediaAssetId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<ImageProcessingJob?> GetWithResultsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .Include(x => x.MediaAsset)
            .Include(x => x.Results)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }
}
