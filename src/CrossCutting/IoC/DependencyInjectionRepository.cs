using Domain.Repositories;
using Infrastructure.Context;
using Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CrossCutting.IoC;

public static class DependencyInjectionRepository
{
    public static IServiceCollection AddRepositories(this IServiceCollection services)
    {
        services.AddScoped(typeof(IRepository<>), typeof(RepositoryBase<>));
        services.AddScoped<IMediaAssetRepository, MediaAssetRepository>();
        services.AddScoped<IPlatformPresetRepository, PlatformPresetRepository>();
        services.AddScoped<IImageProcessingJobRepository, ImageProcessingJobRepository>();
        services.AddScoped<IProcessedImageRepository, ProcessedImageRepository>();
        services.AddScoped<IUserAccountRepository, UserAccountRepository>();
        services.AddScoped<ICreditTransactionRepository, CreditTransactionRepository>();
        services.AddScoped<IUserLibraryItemRepository, UserLibraryItemRepository>();
        services.AddScoped<IFlyerTemplateRepository, FlyerTemplateRepository>();

        return services;
    }

    public static IServiceCollection AddRepositories(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configureDbContext)
    {
        ArgumentNullException.ThrowIfNull(configureDbContext);

        services.AddDbContext<AppDbContext>(configureDbContext);
        return services.AddRepositories();
    }

    public static IServiceCollection AddPostgreSqlRepositories(
        this IServiceCollection services,
        string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string PostgreSQL é obrigatória.", nameof(connectionString));

        return services.AddRepositories(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName)));
    }
}
