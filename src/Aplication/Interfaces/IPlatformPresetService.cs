using Aplication.DTOs.PlatformPresets;
using Domain.Enums;

namespace Aplication.Interfaces;

public interface IPlatformPresetService
{
    Task<PlatformPresetResponse?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPresetResponse>> GetByPlatformAsync(EcommercePlatform platform, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPresetResponse>> GetByImageTypeAsync(PresetImageType imageType, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPresetResponse>> GetByPortalNameAsync(string portalName, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPresetResponse>> GetAvailableForOwnerAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<PlatformPresetResponse> CreateAsync(Guid? ownerId, CreatePlatformPresetRequest request, CancellationToken cancellationToken = default);
    Task<PlatformPresetResponse?> UpdateAsync(Guid id, Guid ownerId, UpdatePlatformPresetRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, Guid ownerId, CancellationToken cancellationToken = default);
}
