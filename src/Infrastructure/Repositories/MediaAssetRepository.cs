using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class MediaAssetRepository : RepositoryBase<MediaAsset>, IMediaAssetRepository
{
    public MediaAssetRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<MediaAsset>> GetByOwnerIdAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.OwnerId == ownerId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<MediaAsset?> GetWithProcessedImagesAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .Include(x => x.ProcessedImages)
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }
}
