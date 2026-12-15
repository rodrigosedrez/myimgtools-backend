using Domain.Entities;
using Domain.Enums;
using Domain.ValueObjects;

namespace MyImgTools.UnitTests.Domain;

public class EntitiesTests
{
    [Fact]
    public void MediaAsset_Image_ShouldIgnoreDurationAndTrimStrings()
    {
        var ownerId = Guid.NewGuid();
        var asset = new MediaAsset(
            ownerId,
            "  produto.jpg  ",
            "  uploads/produto.jpg  ",
            "  image/jpeg  ",
            MediaType.Image,
            102400,
            new Dimensions(1200, 1200),
            durationSeconds: 30);

        Assert.Equal(ownerId, asset.OwnerId);
        Assert.Equal("produto.jpg", asset.OriginalFileName);
        Assert.Equal("uploads/produto.jpg", asset.StorageKey);
        Assert.Equal("image/jpeg", asset.ContentType);
        Assert.Null(asset.DurationSeconds);
        Assert.NotEqual(Guid.Empty, asset.Id);
    }

    [Fact]
    public void MediaAsset_Video_ShouldStoreDurationAndUpdateMetadata()
    {
        var asset = new MediaAsset(
            Guid.NewGuid(),
            "demo.mp4",
            "uploads/demo.mp4",
            "video/mp4",
            MediaType.Video,
            5_000_000,
            durationSeconds: 12.5);

        Assert.Equal(12.5, asset.DurationSeconds);

        asset.UpdateMediaMetadata(new Dimensions(1920, 1080), 15.0);

        Assert.Equal(1920, asset.Dimensions?.Width);
        Assert.Equal(1080, asset.Dimensions?.Height);
        Assert.Equal(15.0, asset.DurationSeconds);
        Assert.NotNull(asset.UpdatedAtUtc);
    }

    [Fact]
    public void MediaAsset_WithEmptyOwner_ShouldThrow()
    {
        Assert.Throws<ArgumentException>(() => new MediaAsset(
            Guid.Empty,
            "file.png",
            "key/file.png",
            "image/png",
            MediaType.Image,
            1000));
    }

    [Fact]
    public void PlatformPreset_CustomWithoutOwner_ShouldThrow()
    {
        Assert.Throws<ArgumentException>(() => new PlatformPreset(
            "Meu Preset",
            EcommercePlatform.MercadoLivre,
            new Dimensions(1200, 1200),
            isSystemDefault: false,
            ownerId: null));
    }

    [Fact]
    public void PlatformPreset_SystemDefault_ShouldClearOwnerIdAndAllowUpdate()
    {
        var preset = new PlatformPreset(
            "Mercado Livre Principal",
            EcommercePlatform.MercadoLivre,
            new Dimensions(1200, 1200),
            ImageFormat.WebP,
            quality: 90,
            maxFileSizeBytes: 2_000_000,
            backgroundColorHex: "#FFFFFF",
            isSystemDefault: true,
            ownerId: Guid.NewGuid());

        Assert.Null(preset.OwnerId);
        Assert.True(preset.IsSystemDefault);

        preset.UpdateConfiguration(
            "Mercado Livre HD",
            new Dimensions(1500, 1500),
            ImageFormat.Jpeg,
            85,
            3_000_000,
            "#FAFAFA");

        Assert.Equal("Mercado Livre HD", preset.Name);
        Assert.Equal(1500, preset.TargetDimensions.Width);
        Assert.Equal(ImageFormat.Jpeg, preset.OutputFormat);
        Assert.NotNull(preset.UpdatedAtUtc);
    }

    [Fact]
    public void ImageProcessingJob_CustomCropWithoutArea_ShouldThrow()
    {
        Assert.Throws<ArgumentException>(() => new ImageProcessingJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            CropMode.Custom,
            customCropArea: null));
    }

    [Fact]
    public void ImageProcessingJob_Lifecycle_ShouldTransitionProperly()
    {
        var job = new ImageProcessingJob(
            Guid.NewGuid(),
            Guid.NewGuid(),
            CropMode.Smart,
            videoTimestampSeconds: 3.5);

        Assert.Equal(ProcessingStatus.Pending, job.Status);

        job.StartProcessing();
        Assert.Equal(ProcessingStatus.Processing, job.Status);

        var processed = new ProcessedImage(
            job.MediaAssetId,
            job.Id,
            EcommercePlatform.Shopee,
            "thumb.webp",
            "outputs/thumb.webp",
            ImageFormat.WebP,
            new Dimensions(1024, 1024),
            45000,
            isThumbnail: true);

        job.AddResult(processed);
        job.MarkAsCompleted();

        Assert.Equal(ProcessingStatus.Completed, job.Status);
        Assert.Single(job.Results);
        Assert.NotNull(job.CompletedAtUtc);
    }

    [Fact]
    public void ImageProcessingJob_CompleteWithoutStart_ShouldThrow()
    {
        var job = new ImageProcessingJob(Guid.NewGuid(), Guid.NewGuid());

        Assert.Throws<InvalidOperationException>(() => job.MarkAsCompleted());
    }

    [Fact]
    public void ImageProcessingJob_MarkAsFailed_ShouldSetStatusAndError()
    {
        var job = new ImageProcessingJob(Guid.NewGuid(), Guid.NewGuid());
        job.StartProcessing();

        job.MarkAsFailed("  Falha ao processar frame  ");

        Assert.Equal(ProcessingStatus.Failed, job.Status);
        Assert.Equal("Falha ao processar frame", job.ErrorMessage);
        Assert.NotNull(job.CompletedAtUtc);
    }

    [Fact]
    public void ProcessedImage_WithInvalidFileSize_ShouldThrow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProcessedImage(
            Guid.NewGuid(),
            Guid.NewGuid(),
            EcommercePlatform.Amazon,
            "img.jpg",
            "out/img.jpg",
            ImageFormat.Jpeg,
            new Dimensions(2000, 2000),
            0));
    }
}
