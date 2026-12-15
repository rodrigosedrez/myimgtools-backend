using System.Diagnostics;
using ImageConverterApi.Models;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tga;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace ImageConverterApi.Services;

public interface IImageFormatConverterService
{
    IReadOnlyList<string> SupportedFormats { get; }
    (int Width, int Height) GetDimensions(byte[] imageBytes);
    Task<bool> IsFfmpegAvailableAsync(CancellationToken ct = default);
    Task<ConvertedImageOutput> ConvertAsync(
        byte[] sourceBytes,
        string targetFormat,
        int quality = 88,
        int? resizeWidth = null,
        int? resizeHeight = null,
        int[]? icoSizes = null,
        CancellationToken ct = default);
}

public sealed class ImageFormatConverterService : IImageFormatConverterService
{
    private static readonly string[] Formats = ["png", "jpg", "jpeg", "webp", "avif", "ico", "bmp", "gif", "tiff", "tga"];
    private static readonly int[] DefaultIcoSizes = [16, 32, 48, 256];

    private readonly string _ffmpegPath;

    public ImageFormatConverterService(IOptions<ImageConverterOptions> options)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath;
    }

    public IReadOnlyList<string> SupportedFormats => Formats;

    public (int Width, int Height) GetDimensions(byte[] imageBytes)
    {
        var info = Image.Identify(imageBytes)
            ?? throw new InvalidOperationException("Não foi possível identificar a imagem enviada.");
        return (info.Width, info.Height);
    }

    public async Task<bool> IsFfmpegAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return false;
            await p.WaitForExitAsync(ct);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<ConvertedImageOutput> ConvertAsync(
        byte[] sourceBytes,
        string targetFormat,
        int quality = 88,
        int? resizeWidth = null,
        int? resizeHeight = null,
        int[]? icoSizes = null,
        CancellationToken ct = default)
    {
        var fmt = (targetFormat ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        if (!Formats.Contains(fmt))
            throw new ArgumentException($"Formato '{targetFormat}' não suportado. Suportados: {string.Join(", ", Formats)}.");

        var clampedQuality = Math.Clamp(quality, 1, 100);

        using var image = Image.Load<Rgba32>(sourceBytes);

        if (resizeWidth is > 0 || resizeHeight is > 0)
        {
            var targetW = resizeWidth is > 0 ? Math.Clamp(resizeWidth.Value, 1, 8192) : 0;
            var targetH = resizeHeight is > 0 ? Math.Clamp(resizeHeight.Value, 1, 8192) : 0;
            image.Mutate(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(targetW, targetH),
                Mode = targetW > 0 && targetH > 0 ? ResizeMode.Max : ResizeMode.BoxPad,
                Sampler = KnownResamplers.Lanczos3
            }));
        }

        if (fmt == "ico")
        {
            var sizes = (icoSizes is { Length: > 0 } ? icoSizes : DefaultIcoSizes)
                .Select(s => Math.Clamp(s, 16, 256))
                .Distinct()
                .OrderBy(s => s)
                .ToArray();

            var icoBytes = await EncodeMultiSizeIcoAsync(image, sizes, ct);
            var maxDim = sizes[^1];
            return new ConvertedImageOutput(
                Bytes: icoBytes,
                TargetFormat: "ico",
                ContentType: "image/x-icon",
                FileExtension: ".ico",
                Width: maxDim,
                Height: maxDim,
                IconSizes: sizes,
                Note: $"Ícone Windows/Favicon (.ico) multi-resolução gerado com {sizes.Length} camada(s): {string.Join("px, ", sizes)}px.");
        }

        if (fmt == "avif")
        {
            return await EncodeAvifWithFfmpegOrFallbackAsync(image, clampedQuality, ct);
        }

        using var ms = new MemoryStream();
        string contentType;
        string ext;
        string normalizedFmt = fmt == "jpeg" ? "jpg" : fmt;

        switch (normalizedFmt)
        {
            case "png":
                await image.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
                contentType = "image/png";
                ext = ".png";
                break;

            case "jpg":
                // Fundo branco para JPEG caso a imagem original tenha transparência
                using (var flat = new Image<Rgba32>(image.Width, image.Height, Color.White))
                {
                    flat.Mutate(c => c.DrawImage(image, new Point(0, 0), 1f));
                    await flat.SaveAsJpegAsync(ms, new JpegEncoder { Quality = clampedQuality }, ct);
                }
                contentType = "image/jpeg";
                ext = ".jpg";
                break;

            case "webp":
                await image.SaveAsWebpAsync(ms, new WebpEncoder { Quality = clampedQuality }, ct);
                contentType = "image/webp";
                ext = ".webp";
                break;

            case "bmp":
                await image.SaveAsBmpAsync(ms, new BmpEncoder(), ct);
                contentType = "image/bmp";
                ext = ".bmp";
                break;

            case "gif":
                await image.SaveAsGifAsync(ms, new GifEncoder(), ct);
                contentType = "image/gif";
                ext = ".gif";
                break;

            case "tiff":
                await image.SaveAsTiffAsync(ms, new TiffEncoder(), ct);
                contentType = "image/tiff";
                ext = ".tiff";
                break;

            case "tga":
                await image.SaveAsTgaAsync(ms, new TgaEncoder(), ct);
                contentType = "image/x-tga";
                ext = ".tga";
                break;

            default:
                throw new ArgumentException($"Formato '{targetFormat}' não suportado.");
        }

        return new ConvertedImageOutput(
            Bytes: ms.ToArray(),
            TargetFormat: normalizedFmt,
            ContentType: contentType,
            FileExtension: ext,
            Width: image.Width,
            Height: image.Height);
    }

    // Encoder binário oficial ICO (ICONDIR + ICONDIRENTRY com frames PNG RGBA embutidos — padrão Windows Vista+/Favicon moderno)
    public static async Task<byte[]> EncodeMultiSizeIcoAsync(Image<Rgba32> source, int[] sizes, CancellationToken ct = default)
    {
        var frames = new List<(int Size, byte[] PngBytes)>(sizes.Length);

        foreach (var size in sizes)
        {
            using var clone = source.Clone(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(size, size),
                Mode = ResizeMode.Pad,
                PadColor = Color.Transparent,
                Sampler = KnownResamplers.Lanczos3
            }));

            using var frameMs = new MemoryStream();
            await clone.SaveAsPngAsync(frameMs, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
            frames.Add((size, frameMs.ToArray()));
        }

        using var outMs = new MemoryStream();
        using var writer = new BinaryWriter(outMs);

        // ICONDIR (6 bytes): Reserved (0), Type (1 = ICO), Count
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)frames.Count);

        var dataOffset = 6 + (16 * frames.Count);

        // ICONDIRENTRY (16 bytes cada)
        foreach (var (size, pngBytes) in frames)
        {
            byte dimByte = size >= 256 ? (byte)0 : (byte)size; // 0 significa 256px na especificação ICO
            writer.Write(dimByte);           // bWidth
            writer.Write(dimByte);           // bHeight
            writer.Write((byte)0);           // bColorCount
            writer.Write((byte)0);           // bReserved
            writer.Write((ushort)1);         // wPlanes
            writer.Write((ushort)32);        // wBitCount (RGBA 32-bit)
            writer.Write((uint)pngBytes.Length);
            writer.Write((uint)dataOffset);
            dataOffset += pngBytes.Length;
        }

        foreach (var (_, pngBytes) in frames)
        {
            writer.Write(pngBytes);
        }

        writer.Flush();
        return outMs.ToArray();
    }

    private async Task<ConvertedImageOutput> EncodeAvifWithFfmpegOrFallbackAsync(Image<Rgba32> image, int quality, CancellationToken ct)
    {
        var tempIn = Path.Combine(Path.GetTempPath(), $"conv_in_{Guid.NewGuid():N}.png");
        var tempOut = Path.Combine(Path.GetTempPath(), $"conv_out_{Guid.NewGuid():N}.avif");

        try
        {
            await image.SaveAsPngAsync(tempIn, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
            var crf = Math.Clamp((int)Math.Round(63 - (quality * 0.63)), 0, 63);

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = $"-y -i \"{tempIn}\" -c:v libaom-av1 -still-picture 1 -crf {crf} -cpu-used 6 \"{tempOut}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (proc is not null)
            {
                await proc.WaitForExitAsync(ct);
                if (proc.ExitCode == 0 && File.Exists(tempOut) && new FileInfo(tempOut).Length > 0)
                {
                    var avifBytes = await File.ReadAllBytesAsync(tempOut, ct);
                    return new ConvertedImageOutput(
                        Bytes: avifBytes,
                        TargetFormat: "avif",
                        ContentType: "image/avif",
                        FileExtension: ".avif",
                        Width: image.Width,
                        Height: image.Height,
                        Note: "Convertido para AVIF via FFmpeg (libaom-av1).");
                }
            }
        }
        catch { /* fallback para WebP */ }
        finally
        {
            if (File.Exists(tempIn)) File.Delete(tempIn);
            if (File.Exists(tempOut)) File.Delete(tempOut);
        }

        using var fallbackMs = new MemoryStream();
        await image.SaveAsWebpAsync(fallbackMs, new WebpEncoder { Quality = quality }, ct);
        return new ConvertedImageOutput(
            Bytes: fallbackMs.ToArray(),
            TargetFormat: "webp",
            ContentType: "image/webp",
            FileExtension: ".webp",
            Width: image.Width,
            Height: image.Height,
            Note: "Encoder AVIF indisponível no host; convertido automaticamente para WebP.");
    }
}
