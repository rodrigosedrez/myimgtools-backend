using Domain.Entities;
using Domain.Enums;
using Domain.ValueObjects;
using Infrastructure.Context;
using Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

namespace MyImgTools.UnitTests.Infrastructure;

public class RepositoriesTests
{
    private static AppDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: $"MyImgTools_Test_{Guid.NewGuid()}")
            .Options;

        return new AppDbContext(options);
    }

    [Fact]
    public async Task MediaAssetRepository_CrudAndOwnerQuery_ShouldWork()
    {
        await using var context = CreateInMemoryContext();
        var repo = new MediaAssetRepository(context);

        var owner1 = Guid.NewGuid();
        var owner2 = Guid.NewGuid();

        var asset1 = new MediaAsset(owner1, "a.jpg", "k/a.jpg", "image/jpeg", MediaType.Image, 1000, new Dimensions(800, 800));
        var asset2 = new MediaAsset(owner2, "b.jpg", "k/b.jpg", "image/jpeg", MediaType.Image, 2000, new Dimensions(600, 600));

        await repo.AddAsync(asset1);
        await repo.AddAsync(asset2);

        var fetched = await repo.GetByIdAsync(asset1.Id);
        Assert.NotNull(fetched);
        Assert.Equal("a.jpg", fetched.OriginalFileName);

        var owner1Items = await repo.GetByOwnerIdAsync(owner1);
        Assert.Single(owner1Items);
        Assert.Equal(asset1.Id, owner1Items[0].Id);

        asset1.UpdateMediaMetadata(new Dimensions(1200, 1200));
        await repo.UpdateAsync(asset1);

        var updated = await repo.GetByIdAsync(asset1.Id);
        Assert.Equal(1200, updated?.Dimensions?.Width);

        var deleted = await repo.DeleteByIdAsync(asset2.Id);
        Assert.True(deleted);
        Assert.Null(await repo.GetByIdAsync(asset2.Id));
    }

    [Fact]
    public async Task PlatformPresetRepository_GetByPlatformAndAvailableForOwner_ShouldWork()
    {
        await using var context = CreateInMemoryContext();
        var repo = new PlatformPresetRepository(context);

        var owner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();

        var systemPreset = new PlatformPreset("ML Padrão", EcommercePlatform.MercadoLivre, new Dimensions(1200, 1200), isSystemDefault: true, imageType: PresetImageType.ProductMain);
        var ownerPreset = new PlatformPreset("Shopee Custom", EcommercePlatform.Shopee, new Dimensions(1024, 1024), ownerId: owner, imageType: PresetImageType.StoreBanner);
        var otherPreset = new PlatformPreset("Outro Custom", EcommercePlatform.Amazon, new Dimensions(2000, 2000), ownerId: otherOwner, imageType: PresetImageType.VideoCover);

        await repo.AddAsync(systemPreset);
        await repo.AddAsync(ownerPreset);
        await repo.AddAsync(otherPreset);

        var mlPresets = await repo.GetByPlatformAsync(EcommercePlatform.MercadoLivre);
        Assert.Single(mlPresets);

        var banners = await repo.GetByImageTypeAsync(PresetImageType.StoreBanner);
        Assert.Single(banners);
        Assert.Equal(ownerPreset.Id, banners[0].Id);

        var available = await repo.GetAvailableForOwnerAsync(owner);
        Assert.Equal(2, available.Count);
        Assert.DoesNotContain(available, p => p.Id == otherPreset.Id);
    }

    [Fact]
    public async Task ImageProcessingJobAndProcessedImageRepositories_ShouldPersistAndLoadRelations()
    {
        await using var context = CreateInMemoryContext();
        var assetRepo = new MediaAssetRepository(context);
        var jobRepo = new ImageProcessingJobRepository(context);
        var processedRepo = new ProcessedImageRepository(context);

        var owner = Guid.NewGuid();
        var asset = new MediaAsset(owner, "video.mp4", "k/video.mp4", "video/mp4", MediaType.Video, 90000, durationSeconds: 20);
        await assetRepo.AddAsync(asset);

        var job = new ImageProcessingJob(owner, asset.Id, CropMode.Center, videoTimestampSeconds: 5);
        await jobRepo.AddAsync(job);

        var image = new ProcessedImage(
            asset.Id,
            job.Id,
            EcommercePlatform.Shopee,
            "thumb_shopee.webp",
            "out/thumb_shopee.webp",
            ImageFormat.WebP,
            new Dimensions(1024, 1024),
            32000,
            isThumbnail: true);

        await processedRepo.AddAsync(image);

        var jobWithResults = await jobRepo.GetWithResultsAsync(job.Id);
        Assert.NotNull(jobWithResults);
        Assert.NotNull(jobWithResults.MediaAsset);
        Assert.Single(jobWithResults.Results);

        var assetWithImages = await assetRepo.GetWithProcessedImagesAsync(asset.Id);
        Assert.NotNull(assetWithImages);
        Assert.Single(assetWithImages.ProcessedImages);

        var byJob = await processedRepo.GetByProcessingJobIdAsync(job.Id);
        Assert.Single(byJob);

        var byAsset = await processedRepo.GetByMediaAssetIdAsync(asset.Id);
        Assert.Single(byAsset);
    }
}
