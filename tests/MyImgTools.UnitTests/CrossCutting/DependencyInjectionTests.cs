using Aplication.Interfaces;
using CrossCutting.IoC;
using Domain.Entities;
using Domain.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyImgTools.UnitTests.CrossCutting;

public class DependencyInjectionTests
{
    [Fact]
    public void AddRepositoriesAndAddServices_ShouldResolveAllDependencies()
    {
        var services = new ServiceCollection();

        services.AddRepositories(options =>
            options.UseInMemoryDatabase($"MyImgTools_DI_{Guid.NewGuid()}"));
        services.AddServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        Assert.NotNull(sp.GetRequiredService<IRepository<MediaAsset>>());
        Assert.NotNull(sp.GetRequiredService<IMediaAssetRepository>());
        Assert.NotNull(sp.GetRequiredService<IPlatformPresetRepository>());
        Assert.NotNull(sp.GetRequiredService<IImageProcessingJobRepository>());
        Assert.NotNull(sp.GetRequiredService<IProcessedImageRepository>());

        Assert.NotNull(sp.GetRequiredService<IMediaAssetService>());
        Assert.NotNull(sp.GetRequiredService<IPlatformPresetService>());
        Assert.NotNull(sp.GetRequiredService<IImageProcessingJobService>());
        Assert.NotNull(sp.GetRequiredService<IProcessedImageService>());
    }
}
