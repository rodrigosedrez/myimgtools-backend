using System.Diagnostics;
using System.Globalization;

namespace AiImageStudioApi.Services;

public interface IAiFfmpegHelper
{
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
    Task<byte[]> ExtractFrameAsync(string videoFilePath, double timestampSeconds, CancellationToken ct = default);
}

public sealed class AiFfmpegHelper : IAiFfmpegHelper
{
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = "-version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!p.Start()) return false;
            await p.WaitForExitAsync(ct);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<byte[]> ExtractFrameAsync(string videoFilePath, double timestampSeconds, CancellationToken ct = default)
    {
        var outPng = Path.Combine(Path.GetTempPath(), $"ai_thumb_frame_{Guid.NewGuid():N}.png");
        var ts = Math.Max(0, timestampSeconds).ToString("0.###", CultureInfo.InvariantCulture);

        try
        {
            var (exit, stderr) = await RunAsync($"-y -ss {ts} -i \"{videoFilePath}\" -frames:v 1 -q:v 2 \"{outPng}\"", ct);
            if (exit != 0 || !File.Exists(outPng))
            {
                (exit, stderr) = await RunAsync($"-y -ss 0 -i \"{videoFilePath}\" -frames:v 1 -q:v 2 \"{outPng}\"", ct);
                if (exit != 0 || !File.Exists(outPng))
                    throw new InvalidOperationException($"FFmpeg falhou ao extrair frame do vídeo: {stderr}");
            }

            return await File.ReadAllBytesAsync(outPng, ct);
        }
        finally
        {
            if (File.Exists(outPng)) File.Delete(outPng);
        }
    }

    private static async Task<(int ExitCode, string StdErr)> RunAsync(string args, CancellationToken ct)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        p.Start();
        var errTask = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await errTask);
    }
}
