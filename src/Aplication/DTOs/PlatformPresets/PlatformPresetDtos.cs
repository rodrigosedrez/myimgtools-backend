using Aplication.DTOs.Common;
using Domain.Enums;

namespace Aplication.DTOs.PlatformPresets;

public sealed record CreatePlatformPresetRequest(
    string Name,
    EcommercePlatform Platform,
    DimensionsDto TargetDimensions,
    ImageFormat OutputFormat = ImageFormat.WebP,
    int Quality = 85,
    long? MaxFileSizeBytes = null,
    string? BackgroundColorHex = null,
    bool IsSystemDefault = false,
    PresetImageType ImageType = PresetImageType.ProductMain,
    string? PortalName = null,
    string? PortalUrl = null,
    string? FormattingDescription = null,
    string? SourceUrl = null);

public sealed record UpdatePlatformPresetRequest(
    string Name,
    DimensionsDto TargetDimensions,
    ImageFormat OutputFormat,
    int Quality,
    long? MaxFileSizeBytes = null,
    string? BackgroundColorHex = null,
    PresetImageType? ImageType = null,
    string? PortalName = null,
    string? PortalUrl = null,
    string? FormattingDescription = null,
    string? SourceUrl = null);

public sealed record PlatformPresetResponse(
    Guid Id,
    string Name,
    EcommercePlatform Platform,
    string PortalName,
    string? PortalUrl,
    PresetImageType ImageType,
    DimensionsDto TargetDimensions,
    ImageFormat OutputFormat,
    int Quality,
    long? MaxFileSizeBytes,
    string? BackgroundColorHex,
    string? FormattingDescription,
    string? SourceUrl,
    string FormattingSummaryText,
    bool IsSystemDefault,
    Guid? OwnerId,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc);
