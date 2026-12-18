using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class UserAccountRepository : RepositoryBase<UserAccount>, IUserAccountRepository
{
    public UserAccountRepository(AppDbContext context) : base(context)
    {
    }

    public async Task<UserAccount?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var normalized = username.Trim().ToLowerInvariant();
        return await DbSet.AsNoTracking()
            .OrderByDescending(u => u.IsActive)
            .FirstOrDefaultAsync(u => u.Username.ToLower() == normalized, cancellationToken);
    }

    public async Task<UserAccount?> GetByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        return await DbSet.AsNoTracking()
            .OrderByDescending(u => u.IsActive)
            .FirstOrDefaultAsync(u => u.Email.ToLower() == normalized, cancellationToken);
    }

    public async Task<UserAccount?> GetBySocialEmailAsync(string provider, string socialEmail, CancellationToken cancellationToken = default)
    {
        var normalized = socialEmail.Trim().ToLowerInvariant();
        var prov = provider.Trim().ToLowerInvariant();
        return prov switch
        {
            "google" => await DbSet.AsNoTracking()
                .Where(u => u.IsActive)
                .FirstOrDefaultAsync(
                    u => (u.GoogleEmail != null && u.GoogleEmail.ToLower() == normalized) || u.Email.ToLower() == normalized,
                    cancellationToken),
            "facebook" => await DbSet.AsNoTracking()
                .Where(u => u.IsActive)
                .FirstOrDefaultAsync(
                    u => (u.FacebookEmail != null && u.FacebookEmail.ToLower() == normalized) || u.Email.ToLower() == normalized,
                    cancellationToken),
            _ => null
        };
    }

    public async Task<UserAccount?> GetSingleAdminAsync(CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .FirstOrDefaultAsync(u => u.IsAdmin, cancellationToken);
    }

    public async Task<bool> AnyAdminExistsAsync(CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .AnyAsync(u => u.IsAdmin, cancellationToken);
    }
}
