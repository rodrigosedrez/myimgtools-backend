using AiImageStudioApi.Models;
using Microsoft.Extensions.Options;

namespace AiImageStudioApi.Services;

public interface IAiLocalStorage
{
    Task<string> SaveAsync(string fileName, byte[] bytes, CancellationToken ct = default);
    string? ResolveSafePath(string storageKey);
}

public sealed class AiLocalStorage : IAiLocalStorage
{
    private readonly string _rootPath;

    public AiLocalStorage(IOptions<AiStudioOptions> options)
    {
        _rootPath = Path.GetFullPath(options.Value.StoragePath);
        Directory.CreateDirectory(_rootPath);
    }

    public async Task<string> SaveAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var safeFile = Path.GetFileName(fileName);
        var key = $"ai/{DateTime.UtcNow:yyyyMMdd}/{Guid.NewGuid():N}_{safeFile}";
        var fullPath = Path.Combine(_rootPath, key.Replace('/', Path.DirectorySeparatorChar));

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, bytes, ct);
        return key;
    }

    public string? ResolveSafePath(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
            return null;

        var combined = Path.GetFullPath(Path.Combine(_rootPath, storageKey.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
            return null;

        return File.Exists(combined) ? combined : null;
    }
}
