using Domain.Entities;

namespace Domain.Repositories;

public interface IFlyerTemplateRepository : IRepository<FlyerTemplate>
{
    Task<bool> ExistsBySignatureHashAsync(string layoutSignatureHash, CancellationToken cancellationToken = default);
    Task<int> CountAllAsync(CancellationToken cancellationToken = default);
}
