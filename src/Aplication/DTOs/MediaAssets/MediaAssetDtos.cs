using Aplication.DTOs.Common;
using Aplication.DTOs.ProcessedImages;
using Domain.Enums;

namespace Aplication.DTOs.MediaAssets;

public sealed record CreateMediaAssetRequest(
    string OriginalFileName,
    string StorageKey,
    string ContentType,
    MediaType MediaType,
    long FileSizeBytes,
    DimensionsDto? Dimensions = null,
    double? DurationSeconds = null);

public sealed record UpdateMediaAssetMetadataRequest(
    DimensionsDto Dimensions,
    double? DurationSeconds = null);

public sealed record MediaAssetResponse(
    Guid Id,
    Guid OwnerId,
    string OriginalFileName,
    string StorageKey,
    string ContentType,
    MediaType MediaType,
    long FileSizeBytes,
    DimensionsDto? Dimensions,
    double? DurationSeconds,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc,
    IReadOnlyCollection<ProcessedImageResponse> ProcessedImages);
