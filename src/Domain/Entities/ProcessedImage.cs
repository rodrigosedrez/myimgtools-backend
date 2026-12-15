using Domain.Common;
using Domain.Enums;
using Domain.ValueObjects;

namespace Domain.Entities;

public class ProcessedImage : EntityBase
{
    public Guid MediaAssetId { get; private set; }
    public Guid ProcessingJobId { get; private set; }
    public Guid? PlatformPresetId { get; private set; }
    public EcommercePlatform Platform { get; private set; }
    public string FileName { get; private set; } = string.Empty;
    public string StorageKey { get; private set; } = string.Empty;
    public string? ThumbnailStorageKey { get; private set; }
    public string? ZipArchiveStorageKey { get; private set; }
    public ImageFormat Format { get; private set; }
    public Dimensions Dimensions { get; private set; } = null!;
    public long FileSizeBytes { get; private set; }
    public bool IsThumbnail { get; private set; }

    protected ProcessedImage() { }

    public ProcessedImage(
        Guid mediaAssetId,
        Guid processingJobId,
        EcommercePlatform platform,
        string fileName,
        string storageKey,
        ImageFormat format,
        Dimensions dimensions,
        long fileSizeBytes,
        bool isThumbnail = false,
        Guid? platformPresetId = null,
        string? thumbnailStorageKey = null,
        string? zipArchiveStorageKey = null)
    {
        if (mediaAssetId == Guid.Empty)
            throw new ArgumentException("MediaAssetId cannot be empty.", nameof(mediaAssetId));

        if (processingJobId == Guid.Empty)
            throw new ArgumentException("ProcessingJobId cannot be empty.", nameof(processingJobId));

        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("FileName is required.", nameof(fileName));

        if (string.IsNullOrWhiteSpace(storageKey))
            throw new ArgumentException("StorageKey is required.", nameof(storageKey));

        ArgumentNullException.ThrowIfNull(dimensions);

        if (fileSizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(fileSizeBytes), "FileSizeBytes must be greater than zero.");

        MediaAssetId = mediaAssetId;
        ProcessingJobId = processingJobId;
        PlatformPresetId = platformPresetId;
        Platform = platform;
        FileName = fileName.Trim();
        StorageKey = storageKey.Trim();
        ThumbnailStorageKey = string.IsNullOrWhiteSpace(thumbnailStorageKey) ? null : thumbnailStorageKey.Trim();
        ZipArchiveStorageKey = string.IsNullOrWhiteSpace(zipArchiveStorageKey) ? null : zipArchiveStorageKey.Trim();
        Format = format;
        Dimensions = dimensions;
        FileSizeBytes = fileSizeBytes;
        IsThumbnail = isThumbnail;
    }
}
