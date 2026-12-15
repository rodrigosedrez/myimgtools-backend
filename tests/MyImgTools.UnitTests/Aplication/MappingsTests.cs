using Aplication.DTOs.Common;
using Aplication.Mappings;
using Domain.Entities;
using Domain.Enums;
using Domain.ValueObjects;

namespace MyImgTools.UnitTests.Aplication;

public class MappingsTests
{
    [Fact]
    public void Dimensions_And_CropArea_ShouldMapBothWays()
    {
        var dimensionsDto = new DimensionsDto(1200, 800);
        var dimensions = dimensionsDto.ToValueObject();
        var mappedBack = dimensions.ToDto();

        Assert.Equal(1200, mappedBack.Width);
        Assert.Equal(800, mappedBack.Height);
        Assert.Equal(1.5, mappedBack.AspectRatio);

        var cropDto = new CropAreaDto(15, 25, 300, 300);
        var crop = cropDto.ToValueObject();
        var cropBack = crop.ToDto();

        Assert.Equal(cropDto, cropBack);
    }

    [Fact]
    public void Entities_ShouldMapToResponseDtos()
    {
        var ownerId = Guid.NewGuid();
        var asset = new MediaAsset(ownerId, "foto.png", "s3/foto.png", "image/png", MediaType.Image, 50000, new Dimensions(1000, 1000));
        var job = new ImageProcessingJob(ownerId, asset.Id, CropMode.Custom, new CropArea(0, 0, 500, 500));
        var processed = new ProcessedImage(asset.Id, job.Id, EcommercePlatform.MercadoLivre, "ml.webp", "out/ml.webp", ImageFormat.WebP, new Dimensions(1200, 1200), 40000, isThumbnail: true);
        asset.AddProcessedImage(processed);
        job.AddResult(processed);

        var preset = new PlatformPreset("Amazon HD", EcommercePlatform.Amazon, new Dimensions(2000, 2000), isSystemDefault: true);

        var assetResponse = asset.ToResponse();
        var jobResponse = job.ToResponse();
        var presetResponse = preset.ToResponse();

        Assert.Equal(asset.Id, assetResponse.Id);
        Assert.Single(assetResponse.ProcessedImages);

        Assert.Equal(job.Id, jobResponse.Id);
        Assert.NotNull(jobResponse.CustomCropArea);
        Assert.Single(jobResponse.Results);

        Assert.Equal(preset.Id, presetResponse.Id);
        Assert.Equal(2000, presetResponse.TargetDimensions.Width);
    }
}
