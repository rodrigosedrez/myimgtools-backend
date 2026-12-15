using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class PlatformPresetRepository : RepositoryBase<PlatformPreset>, IPlatformPresetRepository
{
    public PlatformPresetRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<PlatformPreset>> GetByPlatformAsync(EcommercePlatform platform, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.Platform == platform)
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlatformPreset>> GetByImageTypeAsync(PresetImageType imageType, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.ImageType == imageType)
            .OrderBy(x => x.Platform)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlatformPreset>> GetByPortalNameAsync(string portalName, CancellationToken cancellationToken = default)
    {
        var normalized = portalName.Trim().ToLower();
        return await DbSet
            .AsNoTracking()
            .Where(x => x.PortalName.ToLower() == normalized)
            .OrderBy(x => x.ImageType)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlatformPreset>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0)
            return [];

        return await DbSet
            .AsNoTracking()
            .Where(x => idList.Contains(x.Id))
            .OrderBy(x => x.ImageType)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlatformPreset>> GetAvailableForOwnerAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        return await DbSet
            .AsNoTracking()
            .Where(x => x.IsSystemDefault || x.OwnerId == ownerId)
            .OrderBy(x => x.Platform)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);
    }
}
