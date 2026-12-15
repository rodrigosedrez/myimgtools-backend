using MediaProcessorApi.Models;
using Microsoft.Extensions.Options;

namespace MediaProcessorApi.Services;

public interface ILocalMediaStorage
{
    Task<string> SaveAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default);
    string? ResolveSafePath(string storageKey);
}

public sealed class LocalMediaStorage : ILocalMediaStorage
{
    private readonly string _rootPath;

    public LocalMediaStorage(IOptions<MediaProcessorOptions> options)
    {
        _rootPath = Path.GetFullPath(options.Value.StoragePath);
        Directory.CreateDirectory(_rootPath);
    }

    public async Task<string> SaveAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default)
    {
        var safeFile = Path.GetFileName(fileName);
        var uniqueKey = $"{DateTime.UtcNow:yyyyMMdd}/{Guid.NewGuid():N}_{safeFile}";
        var fullPath = Path.Combine(_rootPath, uniqueKey.Replace('/', Path.DirectorySeparatorChar));

        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
        return uniqueKey;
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
