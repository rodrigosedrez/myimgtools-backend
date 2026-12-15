using Aplication.DTOs.Common;
using Domain.Enums;
using MediaProcessorApi.Models;
using MediaProcessorApi.Services;
using Microsoft.Extensions.Options;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MyImgTools.UnitTests.MediaProcessorApi;

public class ImageProcessingEngineTests
{
    private static byte[] CreateSamplePngBytes(int width = 400, int height = 200)
    {
        using var img = new Image<Rgba32>(width, height, Color.CornflowerBlue);
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Theory]
    [InlineData(ImageFormat.WebP, "image/webp", ".webp")]
    [InlineData(ImageFormat.Jpeg, "image/jpeg", ".jpg")]
    [InlineData(ImageFormat.Png, "image/png", ".png")]
    public async Task ProcessImageAsync_ShouldResizeAndConvertFormats(ImageFormat format, string expectedMime, string expectedExt)
    {
        var ffmpeg = new Mock<IFfmpegRunner>();
        var engine = new ImageProcessingEngine(ffmpeg.Object);
        var source = CreateSamplePngBytes(400, 200);

        var output = await engine.ProcessImageAsync(source, new ImageTransformSpec(
            Label: "Test",
            TargetWidth: 150,
            TargetHeight: 150,
            OutputFormat: format,
            Quality: 85,
            CropMode: CropMode.Fit,
            BackgroundColorHex: "#FFFFFF"));

        Assert.Equal(150, output.Width);
        Assert.Equal(150, output.Height);
        Assert.Equal(expectedMime, output.ContentType);
        Assert.Equal(expectedExt, output.FileExtension);
        Assert.Equal(format, output.EffectiveFormat);
        Assert.True(output.Bytes.Length > 0);
    }

    [Fact]
    public async Task ProcessImageAsync_CustomCrop_ShouldApplyCropAndResize()
    {
        var ffmpeg = new Mock<IFfmpegRunner>();
        var engine = new ImageProcessingEngine(ffmpeg.Object);
        var source = CreateSamplePngBytes(500, 500);

        var output = await engine.ProcessImageAsync(source, new ImageTransformSpec(
            Label: "Custom Crop",
            TargetWidth: 200,
            TargetHeight: 100,
            OutputFormat: ImageFormat.WebP,
            CropMode: CropMode.Custom,
            CustomCropArea: new CropAreaDto(50, 50, 300, 150)));

        Assert.Equal(200, output.Width);
        Assert.Equal(100, output.Height);
        Assert.Equal(ImageFormat.WebP, output.EffectiveFormat);
    }

    [Fact]
    public async Task ProcessImageAsync_Avif_ShouldUseFfmpegOrFallbackToWebP()
    {
        var ffmpeg = new Mock<IFfmpegRunner>();
        ffmpeg.Setup(f => f.EncodeAvifAsync(It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, (byte[]?)null, "encoder ausente"));

        var engine = new ImageProcessingEngine(ffmpeg.Object);
        var source = CreateSamplePngBytes(200, 200);

        var output = await engine.ProcessImageAsync(source, new ImageTransformSpec(
            Label: "Avif Fallback",
            TargetWidth: 100,
            TargetHeight: 100,
            OutputFormat: ImageFormat.Avif));

        Assert.Equal(ImageFormat.WebP, output.EffectiveFormat);
        Assert.NotNull(output.Note);
        Assert.Contains("WebP", output.Note);
    }

    [Fact]
    public async Task LocalMediaStorage_ShouldSaveAndBlockPathTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"myimgtools_storage_{Guid.NewGuid():N}");
        try
        {
            var storage = new LocalMediaStorage(Options.Create(new MediaProcessorOptions { StoragePath = tempDir }));
            var key = await storage.SaveAsync("foto.webp", [1, 2, 3, 4]);

            var resolved = storage.ResolveSafePath(key);
            Assert.NotNull(resolved);
            Assert.True(File.Exists(resolved));

            // Path traversal deve ser bloqueado
            Assert.Null(storage.ResolveSafePath("../../Windows/win.ini"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
