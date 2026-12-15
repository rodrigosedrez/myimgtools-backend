using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class FlyerTemplateRepository : RepositoryBase<FlyerTemplate>, IFlyerTemplateRepository
{
    public FlyerTemplateRepository(AppDbContext context) : base(context)
    {
    }

    public Task<bool> ExistsBySignatureHashAsync(string layoutSignatureHash, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(layoutSignatureHash))
            return Task.FromResult(false);

        return Context.FlyerTemplates
            .AsNoTracking()
            .AnyAsync(t => t.LayoutSignatureHash == layoutSignatureHash, cancellationToken);
    }

    public Task<int> CountAllAsync(CancellationToken cancellationToken = default)
    {
        return Context.FlyerTemplates.CountAsync(cancellationToken);
    }
}
