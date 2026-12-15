using Domain.Common;
using Domain.Enums;
using Domain.ValueObjects;

namespace Domain.Entities;

public class MediaAsset : EntityBase
{
    private readonly List<ProcessedImage> _processedImages = [];

    public Guid OwnerId { get; private set; }
    public string OriginalFileName { get; private set; } = string.Empty;
    public string StorageKey { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
    public MediaType MediaType { get; private set; }
    public long FileSizeBytes { get; private set; }
    public Dimensions? Dimensions { get; private set; }
    public double? DurationSeconds { get; private set; }

    public IReadOnlyCollection<ProcessedImage> ProcessedImages => _processedImages.AsReadOnly();

    protected MediaAsset() { }

    public MediaAsset(
        Guid ownerId,
        string originalFileName,
        string storageKey,
        string contentType,
        MediaType mediaType,
        long fileSizeBytes,
        Dimensions? dimensions = null,
        double? durationSeconds = null)
    {
        if (ownerId == Guid.Empty)
            throw new ArgumentException("OwnerId cannot be empty.", nameof(ownerId));

        if (string.IsNullOrWhiteSpace(originalFileName))
            throw new ArgumentException("OriginalFileName is required.", nameof(originalFileName));

        if (string.IsNullOrWhiteSpace(storageKey))
            throw new ArgumentException("StorageKey is required.", nameof(storageKey));

        if (string.IsNullOrWhiteSpace(contentType))
            throw new ArgumentException("ContentType is required.", nameof(contentType));

        if (fileSizeBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(fileSizeBytes), "FileSizeBytes must be greater than zero.");

        if (durationSeconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "DurationSeconds cannot be negative.");

        OwnerId = ownerId;
        OriginalFileName = originalFileName.Trim();
        StorageKey = storageKey.Trim();
        ContentType = contentType.Trim();
        MediaType = mediaType;
        FileSizeBytes = fileSizeBytes;
        Dimensions = dimensions;
        DurationSeconds = mediaType == MediaType.Video ? durationSeconds : null;
    }

    public void UpdateMediaMetadata(Dimensions dimensions, double? durationSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(dimensions);

        if (durationSeconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "DurationSeconds cannot be negative.");

        Dimensions = dimensions;
        DurationSeconds = MediaType == MediaType.Video ? durationSeconds : null;
        MarkAsUpdated();
    }

    public void AddProcessedImage(ProcessedImage processedImage)
    {
        ArgumentNullException.ThrowIfNull(processedImage);
        _processedImages.Add(processedImage);
        MarkAsUpdated();
    }
}
