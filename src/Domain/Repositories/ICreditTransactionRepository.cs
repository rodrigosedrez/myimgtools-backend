using Domain.Entities;

namespace Domain.Repositories;

public interface ICreditTransactionRepository : IRepository<CreditTransaction>
{
    Task<IReadOnlyList<CreditTransaction>> GetByUserIdAsync(Guid userAccountId, int limit = 50, CancellationToken cancellationToken = default);
    Task<bool> ExistsByExternalReferenceAsync(string externalReference, CancellationToken cancellationToken = default);
}
