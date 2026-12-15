using Domain.Entities;
using Domain.Enums;

namespace Domain.Repositories;

public interface IPlatformPresetRepository : IRepository<PlatformPreset>
{
    Task<IReadOnlyList<PlatformPreset>> GetByPlatformAsync(EcommercePlatform platform, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPreset>> GetByImageTypeAsync(PresetImageType imageType, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPreset>> GetByPortalNameAsync(string portalName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPreset>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPreset>> GetAvailableForOwnerAsync(Guid ownerId, CancellationToken cancellationToken = default);
}
