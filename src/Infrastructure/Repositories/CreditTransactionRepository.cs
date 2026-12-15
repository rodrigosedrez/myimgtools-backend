using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class CreditTransactionRepository : RepositoryBase<CreditTransaction>, ICreditTransactionRepository
{
    public CreditTransactionRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<IReadOnlyList<CreditTransaction>> GetByUserIdAsync(
        Guid userAccountId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        return await DbSet.AsNoTracking()
            .Where(t => t.UserAccountId == userAccountId)
            .OrderByDescending(t => t.CreatedAtUtc)
            .Take(safeLimit)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> ExistsByExternalReferenceAsync(
        string externalReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalReference))
            return false;

        var normalized = externalReference.Trim();
        return await DbSet.AsNoTracking()
            .AnyAsync(t => t.ExternalReference == normalized, cancellationToken);
    }
}
