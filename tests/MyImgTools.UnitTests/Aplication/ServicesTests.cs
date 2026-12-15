using Aplication.DTOs.Common;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.PlatformPresets;
using Aplication.DTOs.ProcessedImages;
using Aplication.Services;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Domain.ValueObjects;
using Moq;

namespace MyImgTools.UnitTests.Aplication;

public class ServicesTests
{
    [Fact]
    public async Task MediaAssetService_GetById_ShouldReturnNullWhenOwnerDiffers()
    {
        var repo = new Mock<IMediaAssetRepository>();
        var realOwner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        var asset = new MediaAsset(realOwner, "p.jpg", "k/p.jpg", "image/jpeg", MediaType.Image, 1200);

        repo.Setup(r => r.GetWithProcessedImagesAsync(asset.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(asset);

        var service = new MediaAssetService(repo.Object);

        var resultOther = await service.GetByIdAsync(asset.Id, otherOwner);
        var resultOwner = await service.GetByIdAsync(asset.Id, realOwner);

        Assert.Null(resultOther);
        Assert.NotNull(resultOwner);
        Assert.Equal(asset.Id, resultOwner.Id);
    }

    [Fact]
    public async Task MediaAssetService_CreateAndUpdateMetadata_ShouldCallRepository()
    {
        var repo = new Mock<IMediaAssetRepository>();
        var ownerId = Guid.NewGuid();
        MediaAsset? captured = null;

        repo.Setup(r => r.AddAsync(It.IsAny<MediaAsset>(), It.IsAny<CancellationToken>()))
            .Callback<MediaAsset, CancellationToken>((a, _) => captured = a)
            .Returns(Task.CompletedTask);

        var service = new MediaAssetService(repo.Object);

        var created = await service.CreateAsync(ownerId, new CreateMediaAssetRequest(
            "banner.png",
            "storage/banner.png",
            "image/png",
            MediaType.Image,
            85000,
            new DimensionsDto(1600, 900)));

        Assert.NotNull(captured);
        Assert.Equal(ownerId, created.OwnerId);
        Assert.Equal("banner.png", created.OriginalFileName);

        repo.Setup(r => r.GetByIdAsync(captured!.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(captured);

        var updated = await service.UpdateMetadataAsync(
            captured.Id,
            ownerId,
            new UpdateMediaAssetMetadataRequest(new DimensionsDto(1200, 1200)));

        Assert.NotNull(updated);
        Assert.Equal(1200, updated.Dimensions?.Width);
        repo.Verify(r => r.UpdateAsync(captured, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PlatformPresetService_UpdateSystemDefault_ShouldReturnNull()
    {
        var repo = new Mock<IPlatformPresetRepository>();
        var systemPreset = new PlatformPreset("System ML", EcommercePlatform.MercadoLivre, new Dimensions(1200, 1200), isSystemDefault: true);

        repo.Setup(r => r.GetByIdAsync(systemPreset.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(systemPreset);

        var service = new PlatformPresetService(repo.Object);

        var result = await service.UpdateAsync(
            systemPreset.Id,
            Guid.NewGuid(),
            new UpdatePlatformPresetRequest("Hack", new DimensionsDto(500, 500), ImageFormat.Png, 80));

        Assert.Null(result);
        repo.Verify(r => r.UpdateAsync(It.IsAny<PlatformPreset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImageProcessingJobService_CreateForInvalidOwner_ShouldThrow()
    {
        var jobRepo = new Mock<IImageProcessingJobRepository>();
        var assetRepo = new Mock<IMediaAssetRepository>();
        var presetRepo = new Mock<IPlatformPresetRepository>();
        var asset = new MediaAsset(Guid.NewGuid(), "img.jpg", "k/img.jpg", "image/jpeg", MediaType.Image, 1000);

        assetRepo.Setup(r => r.GetByIdAsync(asset.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(asset);

        var service = new ImageProcessingJobService(jobRepo.Object, assetRepo.Object, presetRepo.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync(Guid.NewGuid(), new CreateImageProcessingJobRequest(asset.Id)));
    }

    [Fact]
    public async Task ImageProcessingJobService_CreateForPortal_ShouldResolveAllPortalImageTypes()
    {
        var ownerId = Guid.NewGuid();
        var asset = new MediaAsset(ownerId, "produto.jpg", "k/produto.jpg", "image/jpeg", MediaType.Image, 50000);
        var p1 = new PlatformPreset("ML Principal", EcommercePlatform.MercadoLivre, new Dimensions(1200, 1200), isSystemDefault: true, imageType: PresetImageType.ProductMain, portalName: "Mercado Livre");
        var p2 = new PlatformPreset("ML Banner", EcommercePlatform.MercadoLivre, new Dimensions(1600, 400), isSystemDefault: true, imageType: PresetImageType.StoreBanner, portalName: "Mercado Livre");
        var p3 = new PlatformPreset("ML Capa Vídeo", EcommercePlatform.MercadoLivre, new Dimensions(1080, 1920), isSystemDefault: true, imageType: PresetImageType.VideoCover, portalName: "Mercado Livre");

        var jobRepo = new Mock<IImageProcessingJobRepository>();
        var assetRepo = new Mock<IMediaAssetRepository>();
        var presetRepo = new Mock<IPlatformPresetRepository>();

        assetRepo.Setup(r => r.GetByIdAsync(asset.Id, It.IsAny<CancellationToken>())).ReturnsAsync(asset);
        presetRepo.Setup(r => r.GetByPortalNameAsync("Mercado Livre", It.IsAny<CancellationToken>()))
            .ReturnsAsync([p1, p2, p3]);

        var service = new ImageProcessingJobService(jobRepo.Object, assetRepo.Object, presetRepo.Object);

        var job = await service.CreateAsync(ownerId, new CreateImageProcessingJobRequest(
            asset.Id,
            TargetPortalName: "Mercado Livre"));

        Assert.Equal("Mercado Livre", job.TargetPortalName);
        Assert.Equal(3, job.TargetPresetIds.Count);
        Assert.Equal(3, job.TargetImageTypes.Count);
        Assert.Contains(PresetImageType.ProductMain, job.TargetImageTypes);
        Assert.Contains(PresetImageType.StoreBanner, job.TargetImageTypes);
        Assert.Contains(PresetImageType.VideoCover, job.TargetImageTypes);
    }

    [Fact]
    public async Task ImageProcessingJobService_StartAndComplete_ShouldTransitionStatus()
    {
        var jobRepo = new Mock<IImageProcessingJobRepository>();
        var assetRepo = new Mock<IMediaAssetRepository>();
        var presetRepo = new Mock<IPlatformPresetRepository>();
        var job = new ImageProcessingJob(Guid.NewGuid(), Guid.NewGuid());

        jobRepo.Setup(r => r.GetByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        jobRepo.Setup(r => r.GetWithResultsAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        var service = new ImageProcessingJobService(jobRepo.Object, assetRepo.Object, presetRepo.Object);

        var started = await service.StartProcessingAsync(job.Id);
        Assert.Equal(ProcessingStatus.Processing, started?.Status);

        var completed = await service.CompleteAsync(job.Id);
        Assert.Equal(ProcessingStatus.Completed, completed?.Status);
    }

    [Fact]
    public async Task ProcessedImageService_CreateAndDelete_ShouldCallRepository()
    {
        var repo = new Mock<IProcessedImageRepository>();
        repo.Setup(r => r.DeleteByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var service = new ProcessedImageService(repo.Object);

        var created = await service.CreateAsync(new CreateProcessedImageRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            EcommercePlatform.Shopee,
            "thumb.webp",
            "out/thumb.webp",
            ImageFormat.WebP,
            new DimensionsDto(1024, 1024),
            24500,
            IsThumbnail: true));

        Assert.Equal("thumb.webp", created.FileName);
        Assert.True(created.IsThumbnail);
        repo.Verify(r => r.AddAsync(It.IsAny<ProcessedImage>(), It.IsAny<CancellationToken>()), Times.Once);

        var deleted = await service.DeleteAsync(created.Id);
        Assert.True(deleted);
    }
}
