using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class UserLibraryItemRepository : RepositoryBase<UserLibraryItem>, IUserLibraryItemRepository
{
    public UserLibraryItemRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<UserLibraryItem>> ListByUserAsync(
        Guid userAccountId,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        var query = Context.UserLibraryItems
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId);

        if (!string.IsNullOrWhiteSpace(category))
        {
            var norm = category.Trim().ToLowerInvariant();
            query = query.Where(x => x.Category == norm);
        }

        return await query
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<UserLibraryItem?> GetByIdForUserAsync(
        Guid id,
        Guid userAccountId,
        CancellationToken cancellationToken = default)
    {
        return await Context.UserLibraryItems
            .FirstOrDefaultAsync(x => x.Id == id && x.UserAccountId == userAccountId, cancellationToken);
    }

    public async Task<UserLibraryItem?> GetByContentHashForUserAsync(
        Guid userAccountId,
        string contentHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(contentHash)) return null;
        return await Context.UserLibraryItems
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserAccountId == userAccountId && x.ContentHash == contentHash, cancellationToken);
    }

    public async Task<int> PurgeExpiredForUserAsync(
        Guid userAccountId,
        DateTime utcNow,
        CancellationToken cancellationToken = default)
    {
        var expired = await Context.UserLibraryItems
            .Where(x => x.UserAccountId == userAccountId && x.ExpiresAtUtc != null && x.ExpiresAtUtc <= utcNow)
            .ToListAsync(cancellationToken);

        if (expired.Count == 0) return 0;

        Context.UserLibraryItems.RemoveRange(expired);
        await Context.SaveChangesAsync(cancellationToken);
        return expired.Count;
    }

    public async Task<int> TrimExcessForUserAsync(
        Guid userAccountId,
        int maxAllowedItems,
        CancellationToken cancellationToken = default)
    {
        if (maxAllowedItems <= 0) return 0;

        var items = await Context.UserLibraryItems
            .Where(x => x.UserAccountId == userAccountId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        if (items.Count <= maxAllowedItems) return 0;

        var toRemove = items.Skip(maxAllowedItems).ToList();
        Context.UserLibraryItems.RemoveRange(toRemove);
        await Context.SaveChangesAsync(cancellationToken);
        return toRemove.Count;
    }

    public async Task<int> TransferOwnershipAsync(
        Guid fromUserId,
        Guid toUserId,
        Func<UserLibraryItem, (string OwnerHash, string ContentHash)> hashFactory,
        bool removeExpiration,
        CancellationToken cancellationToken = default)
    {
        if (fromUserId == Guid.Empty || toUserId == Guid.Empty || fromUserId == toUserId)
            return 0;

        var sourceItems = await Context.UserLibraryItems
            .Where(x => x.UserAccountId == fromUserId)
            .ToListAsync(cancellationToken);

        if (sourceItems.Count == 0)
            return 0;

        var existingTargetHashes = await Context.UserLibraryItems
            .AsNoTracking()
            .Where(x => x.UserAccountId == toUserId)
            .Select(x => x.ContentHash)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, cancellationToken);

        var transferred = 0;
        foreach (var item in sourceItems)
        {
            var (newOwnerHash, newContentHash) = hashFactory(item);
            if (!string.IsNullOrWhiteSpace(newContentHash) && existingTargetHashes.Contains(newContentHash))
            {
                Context.UserLibraryItems.Remove(item);
                continue;
            }

            item.ReassignOwner(toUserId, newOwnerHash, newContentHash, removeExpiration);
            if (!string.IsNullOrWhiteSpace(newContentHash))
                existingTargetHashes.Add(newContentHash);
            transferred++;
        }

        await Context.SaveChangesAsync(cancellationToken);
        return transferred;
    }
}
