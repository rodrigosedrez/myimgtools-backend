using Domain.Enums;
using MediaProcessorApi.Services;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MyImgTools.UnitTests.MediaProcessorApi;

public class EdgeCropTests
{
    private static byte[] SampleFramedImage(int w = 400, int h = 300)
    {
        using var img = new Image<Rgba32>(w, h, Color.Black);
        // Miolo verde (x: 50..350, y: 40..260)
        for (var y = 40; y < 260; y++)
            for (var x = 50; x < 350; x++)
                img[x, y] = new Rgba32(30, 190, 90, 255);

        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task CropByEdgesAsync_SimultaneousStartAndEndOnBothAxes_ShouldExtractCenterAndResize()
    {
        var engine = new ImageProcessingEngine(Mock.Of<IFfmpegRunner>());
        var src = SampleFramedImage(400, 300);

        var output = await engine.CropByEdgesAsync(
            src,
            trimLeft: 50,
            trimRight: 50,
            trimTop: 40,
            trimBottom: 40,
            resizeWidth: 150,
            resizeHeight: 110,
            outputFormat: ImageFormat.Png,
            quality: 90);

        Assert.Equal(150, output.Width);
        Assert.Equal(110, output.Height);

        using var outImg = Image.Load<Rgba32>(output.Bytes);
        // Todas as bordas pretas foram removidas simultaneamente — só restou o miolo verde!
        Assert.True(outImg[0, 0].G > 150);
        Assert.True(outImg[149, 109].G > 150);
    }
}
