using Domain.Enums;
using MediaProcessorApi.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MediaProcessorApi.Services;

public interface IImageProcessingEngine
{
    (int Width, int Height) GetImageDimensions(byte[] imageBytes);
    Task<ImageTransformOutput> ProcessImageAsync(byte[] sourceBytes, ImageTransformSpec spec, CancellationToken cancellationToken = default);
    Task<ImageTransformOutput> CropByEdgesAsync(
        byte[] sourceBytes,
        int trimLeft,
        int trimRight,
        int trimTop,
        int trimBottom,
        int? resizeWidth,
        int? resizeHeight,
        ImageFormat outputFormat,
        int quality = 90,
        CancellationToken cancellationToken = default);
}

public sealed class ImageProcessingEngine : IImageProcessingEngine
{
    private readonly IFfmpegRunner _ffmpegRunner;

    public ImageProcessingEngine(IFfmpegRunner ffmpegRunner)
    {
        _ffmpegRunner = ffmpegRunner;
    }

    public (int Width, int Height) GetImageDimensions(byte[] imageBytes)
    {
        var info = Image.Identify(imageBytes)
            ?? throw new InvalidOperationException("Não foi possível identificar o formato da imagem enviada.");
        return (info.Width, info.Height);
    }

    public async Task<ImageTransformOutput> ProcessImageAsync(
        byte[] sourceBytes,
        ImageTransformSpec spec,
        CancellationToken cancellationToken = default)
    {
        if (spec.TargetWidth <= 0 || spec.TargetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(spec), "Dimensões alvo devem ser maiores que zero.");

        var quality = Math.Clamp(spec.Quality, 1, 100);

        using var image = Image.Load<Rgba32>(sourceBytes);

        // 1. Aplica recorte customizado antes do redimensionamento, se especificado
        if (spec.CropMode == CropMode.Custom && spec.CustomCropArea is not null)
        {
            var cropX = Math.Clamp(spec.CustomCropArea.X, 0, Math.Max(0, image.Width - 1));
            var cropY = Math.Clamp(spec.CustomCropArea.Y, 0, Math.Max(0, image.Height - 1));
            var cropW = Math.Clamp(spec.CustomCropArea.Width, 1, image.Width - cropX);
            var cropH = Math.Clamp(spec.CustomCropArea.Height, 1, image.Height - cropY);

            image.Mutate(ctx => ctx.Crop(new Rectangle(cropX, cropY, cropW, cropH)));
        }

        // 2. Define cor de fundo (ex.: #FFFFFF para marketplaces ou transparente)
        Color? bgColor = null;
        if (!string.IsNullOrWhiteSpace(spec.BackgroundColorHex) &&
            Color.TryParseHex(spec.BackgroundColorHex.Trim(), out var parsedBg))
        {
            bgColor = parsedBg;
        }
        else if (spec.OutputFormat == ImageFormat.Jpeg)
        {
            bgColor = Color.White;
        }

        // 3. Aplica redimensionamento conforme CropMode ou PlacementAnchor (variações Banner / Vertical)
        if (!string.IsNullOrWhiteSpace(spec.PlacementAnchor))
        {
            var anchor = spec.PlacementAnchor.Trim().ToLowerInvariant();
            var fillColor = bgColor ?? SampleBorderColor(image);

            // Reduz proporcionalmente para caber inteira dentro do quadro alvo sem cortar o produto
            image.Mutate(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(spec.TargetWidth, spec.TargetHeight),
                Mode = ResizeMode.Max,
                Sampler = KnownResamplers.Lanczos3
            }));

            var posX = anchor switch
            {
                "left" => 0,
                "right" => Math.Max(0, spec.TargetWidth - image.Width),
                _ => Math.Max(0, (spec.TargetWidth - image.Width) / 2)
            };
            var posY = anchor switch
            {
                "top" => 0,
                "bottom" => Math.Max(0, spec.TargetHeight - image.Height),
                _ => Math.Max(0, (spec.TargetHeight - image.Height) / 2)
            };

            using var placed = new Image<Rgba32>(spec.TargetWidth, spec.TargetHeight, fillColor);
            placed.Mutate(ctx => ctx.DrawImage(image, new Point(posX, posY), 1f));
            return await EncodeOutputAsync(placed, spec.OutputFormat, quality, cancellationToken);
        }

        var resizeMode = spec.CropMode switch
        {
            CropMode.Fit => ResizeMode.Pad,
            CropMode.Fill => ResizeMode.Stretch,
            CropMode.Center => ResizeMode.Crop,
            CropMode.Smart => ResizeMode.Crop,
            CropMode.Custom => ResizeMode.Stretch,
            _ => ResizeMode.Crop
        };

        var resizeOptions = new ResizeOptions
        {
            Size = new Size(spec.TargetWidth, spec.TargetHeight),
            Mode = resizeMode,
            Position = AnchorPositionMode.Center,
            Sampler = KnownResamplers.Lanczos3,
            PadColor = bgColor ?? Color.Transparent
        };

        image.Mutate(ctx =>
        {
            ctx.Resize(resizeOptions);
            if (bgColor.HasValue)
                ctx.BackgroundColor(bgColor.Value);
        });

        return await EncodeOutputAsync(image, spec.OutputFormat, quality, cancellationToken);
    }

    private static Color SampleBorderColor(Image<Rgba32> img)
    {
        long r = 0, g = 0, b = 0, count = 0;
        var stepX = Math.Max(1, img.Width / 24);
        var stepY = Math.Max(1, img.Height / 24);

        img.ProcessPixelRows(accessor =>
        {
            for (var x = 0; x < accessor.Width; x += stepX)
            {
                var topPx = accessor.GetRowSpan(0)[x];
                if (topPx.A > 20) { r += topPx.R; g += topPx.G; b += topPx.B; count++; }
                var botPx = accessor.GetRowSpan(accessor.Height - 1)[x];
                if (botPx.A > 20) { r += botPx.R; g += botPx.G; b += botPx.B; count++; }
            }
            for (var y = 0; y < accessor.Height; y += stepY)
            {
                var row = accessor.GetRowSpan(y);
                var lPx = row[0];
                if (lPx.A > 20) { r += lPx.R; g += lPx.G; b += lPx.B; count++; }
                var rPx = row[accessor.Width - 1];
                if (rPx.A > 20) { r += rPx.R; g += rPx.G; b += rPx.B; count++; }
            }
        });

        if (count == 0) return Color.White;
        return new Color(new Rgba32((byte)(r / count), (byte)(g / count), (byte)(b / count), 255));
    }

    private async Task<ImageTransformOutput> EncodeOutputAsync(
        Image<Rgba32> image,
        ImageFormat outputFormat,
        int quality,
        CancellationToken cancellationToken)
    {
        // 4. Codifica no formato alvo (WebP, Jpeg, Png ou Avif via FFmpeg)
        if (outputFormat == ImageFormat.Avif)
        {
            using var pngMs = new MemoryStream();
            await image.SaveAsPngAsync(pngMs, cancellationToken);

            var (ok, avifBytes, error) = await _ffmpegRunner.EncodeAvifAsync(pngMs.ToArray(), quality, cancellationToken);
            if (ok && avifBytes is { Length: > 0 })
            {
                return new ImageTransformOutput(
                    Bytes: avifBytes,
                    ContentType: "image/avif",
                    FileExtension: ".avif",
                    Width: image.Width,
                    Height: image.Height,
                    EffectiveFormat: ImageFormat.Avif);
            }

            // Fallback seguro para WebP se o ambiente local não tiver encoder AV1
            using var fallbackMs = new MemoryStream();
            await image.SaveAsWebpAsync(fallbackMs, new WebpEncoder { Quality = quality }, cancellationToken);
            return new ImageTransformOutput(
                Bytes: fallbackMs.ToArray(),
                ContentType: "image/webp",
                FileExtension: ".webp",
                Width: image.Width,
                Height: image.Height,
                EffectiveFormat: ImageFormat.WebP,
                Note: $"AVIF indisponível no ambiente ({error}); convertido automaticamente para WebP.");
        }

        using var outMs = new MemoryStream();
        switch (outputFormat)
        {
            case ImageFormat.Jpeg:
                await image.SaveAsJpegAsync(outMs, new JpegEncoder { Quality = quality }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/jpeg", ".jpg", image.Width, image.Height, ImageFormat.Jpeg);

            case ImageFormat.Png:
                await image.SaveAsPngAsync(outMs, new PngEncoder { CompressionLevel = PngCompressionLevel.BestCompression }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/png", ".png", image.Width, image.Height, ImageFormat.Png);

            case ImageFormat.WebP:
            default:
                await image.SaveAsWebpAsync(outMs, new WebpEncoder { Quality = quality }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/webp", ".webp", image.Width, image.Height, ImageFormat.WebP);
        }
    }

    public async Task<ImageTransformOutput> CropByEdgesAsync(
        byte[] sourceBytes,
        int trimLeft,
        int trimRight,
        int trimTop,
        int trimBottom,
        int? resizeWidth,
        int? resizeHeight,
        ImageFormat outputFormat,
        int quality = 90,
        CancellationToken cancellationToken = default)
    {
        var clampedQuality = Math.Clamp(quality, 1, 100);
        using var image = Image.Load<Rgba32>(sourceBytes);

        var left = Math.Clamp(trimLeft, 0, Math.Max(0, image.Width - 1));
        var right = Math.Clamp(trimRight, 0, Math.Max(0, image.Width - 1 - left));
        var top = Math.Clamp(trimTop, 0, Math.Max(0, image.Height - 1));
        var bottom = Math.Clamp(trimBottom, 0, Math.Max(0, image.Height - 1 - top));

        var cropW = Math.Max(1, image.Width - left - right);
        var cropH = Math.Max(1, image.Height - top - bottom);

        image.Mutate(ctx => ctx.Crop(new Rectangle(left, top, cropW, cropH)));

        if (resizeWidth is > 0 || resizeHeight is > 0)
        {
            var targetW = resizeWidth is > 0 ? Math.Clamp(resizeWidth.Value, 1, 8192) : 0;
            var targetH = resizeHeight is > 0 ? Math.Clamp(resizeHeight.Value, 1, 8192) : 0;
            image.Mutate(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(targetW, targetH),
                Mode = targetW > 0 && targetH > 0 ? ResizeMode.Stretch : ResizeMode.Max,
                Sampler = KnownResamplers.Lanczos3
            }));
        }

        if (outputFormat == ImageFormat.Jpeg)
            image.Mutate(ctx => ctx.BackgroundColor(Color.White));

        if (outputFormat == ImageFormat.Avif)
        {
            using var pngMs = new MemoryStream();
            await image.SaveAsPngAsync(pngMs, cancellationToken);
            var (ok, avifBytes, error) = await _ffmpegRunner.EncodeAvifAsync(pngMs.ToArray(), clampedQuality, cancellationToken);
            if (ok && avifBytes is { Length: > 0 })
                return new ImageTransformOutput(avifBytes, "image/avif", ".avif", image.Width, image.Height, ImageFormat.Avif);

            using var fbMs = new MemoryStream();
            await image.SaveAsWebpAsync(fbMs, new WebpEncoder { Quality = clampedQuality }, cancellationToken);
            return new ImageTransformOutput(fbMs.ToArray(), "image/webp", ".webp", image.Width, image.Height, ImageFormat.WebP,
                $"AVIF indisponível ({error}); convertido para WebP.");
        }

        using var outMs = new MemoryStream();
        switch (outputFormat)
        {
            case ImageFormat.Jpeg:
                await image.SaveAsJpegAsync(outMs, new JpegEncoder { Quality = clampedQuality }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/jpeg", ".jpg", image.Width, image.Height, ImageFormat.Jpeg);
            case ImageFormat.Png:
                await image.SaveAsPngAsync(outMs, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/png", ".png", image.Width, image.Height, ImageFormat.Png);
            case ImageFormat.WebP:
            default:
                await image.SaveAsWebpAsync(outMs, new WebpEncoder { Quality = clampedQuality }, cancellationToken);
                return new ImageTransformOutput(outMs.ToArray(), "image/webp", ".webp", image.Width, image.Height, ImageFormat.WebP);
        }
    }
}
