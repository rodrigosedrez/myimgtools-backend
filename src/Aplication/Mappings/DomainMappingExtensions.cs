using Aplication.DTOs.Common;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.PlatformPresets;
using Aplication.DTOs.ProcessedImages;
using Domain.Entities;
using Domain.ValueObjects;

namespace Aplication.Mappings;

public static class DomainMappingExtensions
{
    public static DimensionsDto ToDto(this Dimensions dimensions) =>
        new(dimensions.Width, dimensions.Height, dimensions.AspectRatio);

    public static Dimensions ToValueObject(this DimensionsDto dto) =>
        new(dto.Width, dto.Height);

    public static CropAreaDto ToDto(this CropArea cropArea) =>
        new(cropArea.X, cropArea.Y, cropArea.Width, cropArea.Height);

    public static CropArea ToValueObject(this CropAreaDto dto) =>
        new(dto.X, dto.Y, dto.Width, dto.Height);

    public static ProcessedImageResponse ToResponse(this ProcessedImage entity) =>
        new(
            entity.Id,
            entity.MediaAssetId,
            entity.ProcessingJobId,
            entity.PlatformPresetId,
            entity.Platform,
            entity.FileName,
            entity.StorageKey,
            entity.Format,
            entity.Dimensions.ToDto(),
            entity.FileSizeBytes,
            entity.IsThumbnail,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.ThumbnailStorageKey,
            entity.ZipArchiveStorageKey);

    public static MediaAssetResponse ToResponse(this MediaAsset entity) =>
        new(
            entity.Id,
            entity.OwnerId,
            entity.OriginalFileName,
            entity.StorageKey,
            entity.ContentType,
            entity.MediaType,
            entity.FileSizeBytes,
            entity.Dimensions?.ToDto(),
            entity.DurationSeconds,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.ProcessedImages.Select(x => x.ToResponse()).ToList());

    public static PlatformPresetResponse ToResponse(this PlatformPreset entity) =>
        new(
            entity.Id,
            entity.Name,
            entity.Platform,
            entity.PortalName,
            entity.PortalUrl,
            entity.ImageType,
            entity.TargetDimensions.ToDto(),
            entity.OutputFormat,
            entity.Quality,
            entity.MaxFileSizeBytes,
            entity.BackgroundColorHex,
            entity.FormattingDescription,
            entity.SourceUrl,
            BuildFormattingSummaryText(entity),
            entity.IsSystemDefault,
            entity.OwnerId,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc);

    private static string BuildFormattingSummaryText(PlatformPreset entity)
    {
        var parts = new List<string>
        {
            $"{entity.TargetDimensions.Width}x{entity.TargetDimensions.Height} px",
            entity.OutputFormat.ToString(),
            $"Qualidade {entity.Quality}%"
        };

        if (entity.MaxFileSizeBytes.HasValue)
        {
            var mb = entity.MaxFileSizeBytes.Value / 1_000_000d;
            parts.Add($"Máx {mb:0.##} MB");
        }

        if (!string.IsNullOrWhiteSpace(entity.BackgroundColorHex))
            parts.Add($"Fundo {entity.BackgroundColorHex}");

        var specs = string.Join(" · ", parts);
        return string.IsNullOrWhiteSpace(entity.FormattingDescription)
            ? specs
            : $"{entity.FormattingDescription} ({specs})";
    }

    public static ImageProcessingJobResponse ToResponse(this ImageProcessingJob entity) =>
        new(
            entity.Id,
            entity.OwnerId,
            entity.MediaAssetId,
            entity.TargetPlatform,
            entity.TargetPortalName,
            entity.TargetPresetIds.ToList(),
            entity.TargetImageTypes.ToList(),
            entity.Status,
            entity.CropMode,
            entity.CustomCropArea?.ToDto(),
            entity.VideoTimestampSeconds,
            entity.ErrorMessage,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            entity.CompletedAtUtc,
            entity.Results.Select(x => x.ToResponse()).ToList());
}
