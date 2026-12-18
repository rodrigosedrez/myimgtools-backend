using Domain.Entities;

namespace Domain.Repositories;

public interface IUserLibraryItemRepository : IRepository<UserLibraryItem>
{
    Task<IReadOnlyList<UserLibraryItem>> ListByUserAsync(
        Guid userAccountId,
        string? category = null,
        CancellationToken cancellationToken = default);

    Task<UserLibraryItem?> GetByIdForUserAsync(
        Guid id,
        Guid userAccountId,
        CancellationToken cancellationToken = default);

    Task<UserLibraryItem?> GetByContentHashForUserAsync(
        Guid userAccountId,
        string contentHash,
        CancellationToken cancellationToken = default);

    Task<int> PurgeExpiredForUserAsync(
        Guid userAccountId,
        DateTime utcNow,
        CancellationToken cancellationToken = default);

    Task<int> TrimExcessForUserAsync(
        Guid userAccountId,
        int maxAllowedItems,
        CancellationToken cancellationToken = default);

    Task<int> TransferOwnershipAsync(
        Guid fromUserId,
        Guid toUserId,
        Func<UserLibraryItem, (string OwnerHash, string ContentHash)> hashFactory,
        bool removeExpiration,
        CancellationToken cancellationToken = default);
}
