using Domain.Entities;

namespace Domain.Repositories;

public interface IUserAccountRepository : IRepository<UserAccount>
{
    Task<UserAccount?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default);
    Task<UserAccount?> GetByEmailAsync(string email, CancellationToken cancellationToken = default);
    Task<UserAccount?> GetBySocialEmailAsync(string provider, string socialEmail, CancellationToken cancellationToken = default);
    Task<UserAccount?> GetSingleAdminAsync(CancellationToken cancellationToken = default);
    Task<bool> AnyAdminExistsAsync(CancellationToken cancellationToken = default);
}
