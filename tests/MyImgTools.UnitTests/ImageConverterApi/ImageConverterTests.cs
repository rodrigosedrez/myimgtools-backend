using ImageConverterApi.Models;
using ImageConverterApi.Services;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MyImgTools.UnitTests.ImageConverterApi;

public class ImageConverterTests
{
    private static byte[] SamplePng(int w = 128, int h = 128)
    {
        using var img = new Image<Rgba32>(w, h, Color.CornflowerBlue);
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task ConvertAsync_ToIco_ShouldProduceValidMultiSizeWindowsIconHeader()
    {
        var svc = new ImageFormatConverterService(Options.Create(new ImageConverterOptions()));
        var src = SamplePng(256, 256);

        var result = await svc.ConvertAsync(src, "ico", icoSizes: [16, 32, 48, 256]);

        Assert.Equal("ico", result.TargetFormat);
        Assert.Equal("image/x-icon", result.ContentType);
        Assert.Equal(".ico", result.FileExtension);
        Assert.Equal([16, 32, 48, 256], result.IconSizes);

        // Valida cabeçalho binário ICONDIR: 00 00 (Reserved), 01 00 (Type=ICO), 04 00 (4 camadas)
        Assert.True(result.Bytes.Length > 6 + (16 * 4));
        Assert.Equal(0, BitConverter.ToUInt16(result.Bytes, 0));
        Assert.Equal(1, BitConverter.ToUInt16(result.Bytes, 2));
        Assert.Equal(4, BitConverter.ToUInt16(result.Bytes, 4));
        Assert.Equal(16, result.Bytes[6]);       // 1a entrada: 16px
        Assert.Equal(32, result.Bytes[6 + 16]);  // 2a entrada: 32px
        Assert.Equal(48, result.Bytes[6 + 32]);  // 3a entrada: 48px
        Assert.Equal(0, result.Bytes[6 + 48]);   // 4a entrada: 0 == 256px na spec ICO
    }

    [Theory]
    [InlineData("webp", "image/webp", ".webp")]
    [InlineData("jpg", "image/jpeg", ".jpg")]
    [InlineData("png", "image/png", ".png")]
    [InlineData("bmp", "image/bmp", ".bmp")]
    [InlineData("gif", "image/gif", ".gif")]
    [InlineData("tiff", "image/tiff", ".tiff")]
    [InlineData("tga", "image/x-tga", ".tga")]
    public async Task ConvertAsync_ToStandardFormats_ShouldSucceed(string target, string expectedMime, string expectedExt)
    {
        var svc = new ImageFormatConverterService(Options.Create(new ImageConverterOptions()));
        var src = SamplePng(64, 64);

        var result = await svc.ConvertAsync(src, target, quality: 85);

        Assert.Equal(expectedMime, result.ContentType);
        Assert.Equal(expectedExt, result.FileExtension);
        Assert.True(result.Bytes.Length > 0);
    }
}
