using Domain.Common;
using Domain.Enums;
using Domain.ValueObjects;

namespace Domain.Entities;

public class ImageProcessingJob : EntityBase
{
    private readonly List<ProcessedImage> _results = [];
    private List<Guid> _targetPresetIds = [];
    private List<PresetImageType> _targetImageTypes = [];

    public Guid OwnerId { get; private set; }
    public Guid MediaAssetId { get; private set; }
    public MediaAsset? MediaAsset { get; private set; }
    public EcommercePlatform? TargetPlatform { get; private set; }
    public string? TargetPortalName { get; private set; }
    public ProcessingStatus Status { get; private set; }
    public CropMode CropMode { get; private set; }
    public CropArea? CustomCropArea { get; private set; }
    public double? VideoTimestampSeconds { get; private set; }
    public string? ErrorMessage { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }

    public IReadOnlyCollection<Guid> TargetPresetIds => _targetPresetIds.AsReadOnly();
    public IReadOnlyCollection<PresetImageType> TargetImageTypes => _targetImageTypes.AsReadOnly();
    public IReadOnlyCollection<ProcessedImage> Results => _results.AsReadOnly();

    protected ImageProcessingJob() { }

    public ImageProcessingJob(
        Guid ownerId,
        Guid mediaAssetId,
        CropMode cropMode = CropMode.Smart,
        CropArea? customCropArea = null,
        double? videoTimestampSeconds = null,
        EcommercePlatform? targetPlatform = null,
        string? targetPortalName = null,
        IEnumerable<Guid>? targetPresetIds = null,
        IEnumerable<PresetImageType>? targetImageTypes = null)
    {
        if (ownerId == Guid.Empty)
            throw new ArgumentException("OwnerId cannot be empty.", nameof(ownerId));

        if (mediaAssetId == Guid.Empty)
            throw new ArgumentException("MediaAssetId cannot be empty.", nameof(mediaAssetId));

        if (cropMode == CropMode.Custom && customCropArea is null)
            throw new ArgumentException("CustomCropArea is required when CropMode is Custom.", nameof(customCropArea));

        if (videoTimestampSeconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(videoTimestampSeconds), "VideoTimestampSeconds cannot be negative.");

        OwnerId = ownerId;
        MediaAssetId = mediaAssetId;
        TargetPlatform = targetPlatform;
        TargetPortalName = string.IsNullOrWhiteSpace(targetPortalName) ? null : targetPortalName.Trim();
        _targetPresetIds = targetPresetIds?.Where(id => id != Guid.Empty).Distinct().ToList() ?? [];
        _targetImageTypes = targetImageTypes?.Distinct().ToList() ?? [];
        CropMode = cropMode;
        CustomCropArea = cropMode == CropMode.Custom ? customCropArea : null;
        VideoTimestampSeconds = videoTimestampSeconds;
        Status = ProcessingStatus.Pending;
    }

    public void StartProcessing()
    {
        if (Status != ProcessingStatus.Pending)
            throw new InvalidOperationException($"Cannot start processing job in status '{Status}'.");

        Status = ProcessingStatus.Processing;
        ErrorMessage = null;
        MarkAsUpdated();
    }

    public void AddResult(ProcessedImage processedImage)
    {
        ArgumentNullException.ThrowIfNull(processedImage);
        _results.Add(processedImage);
        MarkAsUpdated();
    }

    public void MarkAsCompleted()
    {
        if (Status != ProcessingStatus.Processing)
            throw new InvalidOperationException($"Cannot complete job in status '{Status}'.");

        Status = ProcessingStatus.Completed;
        CompletedAtUtc = DateTime.UtcNow;
        ErrorMessage = null;
        MarkAsUpdated();
    }

    public void MarkAsFailed(string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
            throw new ArgumentException("ErrorMessage is required when failing a job.", nameof(errorMessage));

        Status = ProcessingStatus.Failed;
        ErrorMessage = errorMessage.Trim();
        CompletedAtUtc = DateTime.UtcNow;
        MarkAsUpdated();
    }
}
