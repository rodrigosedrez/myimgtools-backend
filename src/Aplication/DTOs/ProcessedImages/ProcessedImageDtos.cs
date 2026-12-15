using Aplication.DTOs.Common;
using Domain.Enums;

namespace Aplication.DTOs.ProcessedImages;

public sealed record CreateProcessedImageRequest(
    Guid MediaAssetId,
    Guid ProcessingJobId,
    EcommercePlatform Platform,
    string FileName,
    string StorageKey,
    ImageFormat Format,
    DimensionsDto Dimensions,
    long FileSizeBytes,
    bool IsThumbnail = false,
    Guid? PlatformPresetId = null,
    string? ThumbnailStorageKey = null,
    string? ZipArchiveStorageKey = null);

public sealed record ProcessedImageResponse(
    Guid Id,
    Guid MediaAssetId,
    Guid ProcessingJobId,
    Guid? PlatformPresetId,
    EcommercePlatform Platform,
    string FileName,
    string StorageKey,
    ImageFormat Format,
    DimensionsDto Dimensions,
    long FileSizeBytes,
    bool IsThumbnail,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc,
    string? ThumbnailStorageKey = null,
    string? ZipArchiveStorageKey = null);
