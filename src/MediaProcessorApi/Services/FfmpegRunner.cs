using System.Diagnostics;
using System.Globalization;
using MediaProcessorApi.Models;
using Microsoft.Extensions.Options;

namespace MediaProcessorApi.Services;

public interface IFfmpegRunner
{
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);
    Task<byte[]> ExtractVideoFrameAsync(string videoFilePath, double timestampSeconds, CancellationToken cancellationToken = default);
    Task<(bool Succeeded, byte[]? AvifBytes, string? Error)> EncodeAvifAsync(byte[] pngSourceBytes, int quality, CancellationToken cancellationToken = default);
}

public sealed class FfmpegRunner : IFfmpegRunner
{
    private readonly string _ffmpegPath;

    public FfmpegRunner(IOptions<MediaProcessorOptions> options)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(options.Value.FfmpegPath) ? "ffmpeg" : options.Value.FfmpegPath;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    Arguments = "-version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (!process.Start())
                return false;

            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<byte[]> ExtractVideoFrameAsync(
        string videoFilePath,
        double timestampSeconds,
        CancellationToken cancellationToken = default)
    {
        var outputPng = Path.Combine(Path.GetTempPath(), $"frame_{Guid.NewGuid():N}.png");
        var ts = Math.Max(0, timestampSeconds).ToString("0.###", CultureInfo.InvariantCulture);

        try
        {
            var args = $"-y -ss {ts} -i \"{videoFilePath}\" -frames:v 1 -q:v 2 \"{outputPng}\"";
            var (exitCode, stderr) = await RunAsync(args, cancellationToken);

            // Se o timestamp ultrapassar a duração do vídeo, tenta o primeiro frame (0s)
            if (exitCode != 0 || !File.Exists(outputPng))
            {
                var fallbackArgs = $"-y -ss 0 -i \"{videoFilePath}\" -frames:v 1 -q:v 2 \"{outputPng}\"";
                var (fallbackExit, fallbackErr) = await RunAsync(fallbackArgs, cancellationToken);
                if (fallbackExit != 0 || !File.Exists(outputPng))
                    throw new InvalidOperationException($"FFmpeg falhou ao extrair thumbnail do vídeo: {fallbackErr}");
            }

            return await File.ReadAllBytesAsync(outputPng, cancellationToken);
        }
        finally
        {
            if (File.Exists(outputPng))
                File.Delete(outputPng);
        }
    }

    public async Task<(bool Succeeded, byte[]? AvifBytes, string? Error)> EncodeAvifAsync(
        byte[] pngSourceBytes,
        int quality,
        CancellationToken cancellationToken = default)
    {
        var tempIn = Path.Combine(Path.GetTempPath(), $"avif_in_{Guid.NewGuid():N}.png");
        var tempOut = Path.Combine(Path.GetTempPath(), $"avif_out_{Guid.NewGuid():N}.avif");

        try
        {
            await File.WriteAllBytesAsync(tempIn, pngSourceBytes, cancellationToken);

            // Mapeia qualidade 1..100 para CRF 63..12 (menor CRF = melhor qualidade)
            var crf = Math.Clamp((int)Math.Round(63 - (quality / 100.0 * 51)), 12, 63);

            // Tenta libsvtav1 primeiro (muito mais rápido) e depois libaom-av1
            var svtArgs = $"-y -i \"{tempIn}\" -c:v libsvtav1 -crf {crf} -preset 8 -still-picture 1 \"{tempOut}\"";
            var (exitCode, stderr) = await RunAsync(svtArgs, cancellationToken);

            if (exitCode != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length == 0)
            {
                var aomArgs = $"-y -i \"{tempIn}\" -c:v libaom-av1 -crf {crf} -still-picture 1 -cpu-used 6 \"{tempOut}\"";
                (exitCode, stderr) = await RunAsync(aomArgs, cancellationToken);
            }

            if (exitCode != 0 || !File.Exists(tempOut) || new FileInfo(tempOut).Length == 0)
                return (false, null, stderr);

            var bytes = await File.ReadAllBytesAsync(tempOut, cancellationToken);
            return (true, bytes, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            if (File.Exists(tempIn)) File.Delete(tempIn);
            if (File.Exists(tempOut)) File.Delete(tempOut);
        }
    }

    private async Task<(int ExitCode, string StdErr)> RunAsync(string arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdErr = await stdErrTask;
        return (process.ExitCode, stdErr);
    }
}
