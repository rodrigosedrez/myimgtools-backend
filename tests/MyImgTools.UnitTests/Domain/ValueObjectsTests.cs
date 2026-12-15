using Domain.ValueObjects;

namespace MyImgTools.UnitTests.Domain;

public class ValueObjectsTests
{
    [Fact]
    public void Dimensions_WithValidValues_ShouldCalculateAspectRatio()
    {
        var dimensions = new Dimensions(1920, 1080);

        Assert.Equal(1920, dimensions.Width);
        Assert.Equal(1080, dimensions.Height);
        Assert.Equal(1920d / 1080d, dimensions.AspectRatio, precision: 6);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(-10, 100)]
    [InlineData(100, 0)]
    [InlineData(100, -5)]
    public void Dimensions_WithNonPositiveValues_ShouldThrow(int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Dimensions(width, height));
    }

    [Fact]
    public void CropArea_WithValidValues_ShouldCreateInstance()
    {
        var crop = new CropArea(10, 20, 500, 400);

        Assert.Equal(10, crop.X);
        Assert.Equal(20, crop.Y);
        Assert.Equal(500, crop.Width);
        Assert.Equal(400, crop.Height);
    }

    [Theory]
    [InlineData(-1, 0, 100, 100)]
    [InlineData(0, -1, 100, 100)]
    [InlineData(0, 0, 0, 100)]
    [InlineData(0, 0, 100, 0)]
    public void CropArea_WithInvalidValues_ShouldThrow(int x, int y, int width, int height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CropArea(x, y, width, height));
    }
}
