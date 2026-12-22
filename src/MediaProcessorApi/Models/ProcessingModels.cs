using Aplication.DTOs.Common;
using Domain.Enums;

namespace MediaProcessorApi.Models;

public sealed record ImageTransformSpec(
    string Label,
    int TargetWidth,
    int TargetHeight,
    ImageFormat OutputFormat = ImageFormat.WebP,
    int Quality = 85,
    CropMode CropMode = CropMode.Smart,
    CropAreaDto? CustomCropArea = null,
    string? BackgroundColorHex = null,
    EcommercePlatform Platform = EcommercePlatform.Custom,
    PresetImageType ImageType = PresetImageType.ProductMain,
    Guid? PlatformPresetId = null,
    bool IsThumbnail = false,
    string? PlacementAnchor = null,
    string? VariationGroupKey = null);

public sealed record ImageTransformOutput(
    byte[] Bytes,
    string ContentType,
    string FileExtension,
    int Width,
    int Height,
    ImageFormat EffectiveFormat,
    string? Note = null);

public sealed record GeneratedMediaItem(
    string Label,
    string FileName,
    string StorageKey,
    string DownloadUrl,
    string ContentType,
    ImageFormat Format,
    PresetImageType ImageType,
    EcommercePlatform Platform,
    int Width,
    int Height,
    long FileSizeBytes,
    bool IsThumbnail,
    Guid? PlatformPresetId,
    Guid? MainApiProcessedImageId,
    string? Note = null,
    string? ThumbnailStorageKey = null,
    string? ThumbnailDownloadUrl = null,
    string? VariationGroupKey = null);

public sealed record MediaProcessBatchResponse(
    string OriginalFileName,
    MediaType MediaType,
    long OriginalSizeBytes,
    int? SourceWidth,
    int? SourceHeight,
    double? VideoTimestampSeconds,
    string? TargetPortalName,
    Guid? MainApiMediaAssetId,
    Guid? MainApiJobId,
    bool SyncedWithMainApi,
    string? MainApiSyncWarning,
    IReadOnlyList<GeneratedMediaItem> Outputs,
    string? ZipArchiveStorageKey = null,
    string? ZipArchiveDownloadUrl = null,
    long? ZipArchiveSizeBytes = null,
    string? StorageBucket = null,
    string? StorageProvider = null,
    bool StoredInCloudflareR2 = false);

public sealed record EdgeCropResponse(
    string OriginalFileName,
    int SourceWidth,
    int SourceHeight,
    int TrimLeft,
    int TrimRight,
    int TrimTop,
    int TrimBottom,
    int CroppedWidth,
    int CroppedHeight,
    string OutputFileName,
    string StorageKey,
    string DownloadUrl,
    string ContentType,
    ImageFormat Format,
    int OutputWidth,
    int OutputHeight,
    long OutputSizeBytes,
    string StorageBucket,
    bool StoredInCloudflareR2,
    string? Note = null);

public sealed record FilterZipRequest(
    string ZipStorageKey,
    List<string>? SelectedFileNames,
    string? OutputFileName = null);
