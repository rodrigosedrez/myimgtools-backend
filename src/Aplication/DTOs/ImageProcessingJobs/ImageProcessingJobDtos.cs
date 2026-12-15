using Aplication.DTOs.Common;
using Aplication.DTOs.ProcessedImages;
using Domain.Enums;

namespace Aplication.DTOs.ImageProcessingJobs;

public sealed record CreateImageProcessingJobRequest(
    Guid MediaAssetId,
    CropMode CropMode = CropMode.Smart,
    CropAreaDto? CustomCropArea = null,
    double? VideoTimestampSeconds = null,
    EcommercePlatform? TargetPlatform = null,
    string? TargetPortalName = null,
    IReadOnlyCollection<Guid>? TargetPresetIds = null);

public sealed record FailImageProcessingJobRequest(string ErrorMessage);

public sealed record ImageProcessingJobResponse(
    Guid Id,
    Guid OwnerId,
    Guid MediaAssetId,
    EcommercePlatform? TargetPlatform,
    string? TargetPortalName,
    IReadOnlyCollection<Guid> TargetPresetIds,
    IReadOnlyCollection<PresetImageType> TargetImageTypes,
    ProcessingStatus Status,
    CropMode CropMode,
    CropAreaDto? CustomCropArea,
    double? VideoTimestampSeconds,
    string? ErrorMessage,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc,
    DateTime? CompletedAtUtc,
    IReadOnlyCollection<ProcessedImageResponse> Results);
