using Domain.Common;
using Domain.Enums;
using Domain.ValueObjects;

namespace Domain.Entities;

public class PlatformPreset : EntityBase
{
    public string Name { get; private set; } = string.Empty;
    public EcommercePlatform Platform { get; private set; }
    public string PortalName { get; private set; } = string.Empty;
    public string? PortalUrl { get; private set; }
    public PresetImageType ImageType { get; private set; } = PresetImageType.ProductMain;
    public Dimensions TargetDimensions { get; private set; } = null!;
    public ImageFormat OutputFormat { get; private set; }
    public int Quality { get; private set; }
    public long? MaxFileSizeBytes { get; private set; }
    public string? BackgroundColorHex { get; private set; }
    public string? FormattingDescription { get; private set; }
    public string? SourceUrl { get; private set; }
    public bool IsSystemDefault { get; private set; }
    public Guid? OwnerId { get; private set; }

    protected PlatformPreset() { }

    public PlatformPreset(
        string name,
        EcommercePlatform platform,
        Dimensions targetDimensions,
        ImageFormat outputFormat = ImageFormat.WebP,
        int quality = 85,
        long? maxFileSizeBytes = null,
        string? backgroundColorHex = null,
        bool isSystemDefault = false,
        Guid? ownerId = null,
        PresetImageType imageType = PresetImageType.ProductMain,
        string? portalName = null,
        string? portalUrl = null,
        string? formattingDescription = null,
        string? sourceUrl = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name is required.", nameof(name));

        ArgumentNullException.ThrowIfNull(targetDimensions);

        if (quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), "Quality must be between 1 and 100.");

        if (maxFileSizeBytes is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFileSizeBytes), "MaxFileSizeBytes must be greater than zero.");

        if (!isSystemDefault && (!ownerId.HasValue || ownerId.Value == Guid.Empty))
            throw new ArgumentException("Custom presets must have a valid OwnerId.", nameof(ownerId));

        Name = name.Trim();
        Platform = platform;
        PortalName = string.IsNullOrWhiteSpace(portalName) ? platform.ToString() : portalName.Trim();
        PortalUrl = string.IsNullOrWhiteSpace(portalUrl) ? null : portalUrl.Trim();
        ImageType = imageType;
        TargetDimensions = targetDimensions;
        OutputFormat = outputFormat;
        Quality = quality;
        MaxFileSizeBytes = maxFileSizeBytes;
        BackgroundColorHex = string.IsNullOrWhiteSpace(backgroundColorHex) ? null : backgroundColorHex.Trim();
        FormattingDescription = string.IsNullOrWhiteSpace(formattingDescription) ? null : formattingDescription.Trim();
        SourceUrl = string.IsNullOrWhiteSpace(sourceUrl) ? null : sourceUrl.Trim();
        IsSystemDefault = isSystemDefault;
        OwnerId = isSystemDefault ? null : ownerId;
    }

    public void UpdateConfiguration(
        string name,
        Dimensions targetDimensions,
        ImageFormat outputFormat,
        int quality,
        long? maxFileSizeBytes = null,
        string? backgroundColorHex = null,
        PresetImageType? imageType = null,
        string? portalName = null,
        string? portalUrl = null,
        string? formattingDescription = null,
        string? sourceUrl = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Preset name is required.", nameof(name));

        ArgumentNullException.ThrowIfNull(targetDimensions);

        if (quality is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(quality), "Quality must be between 1 and 100.");

        if (maxFileSizeBytes is <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFileSizeBytes), "MaxFileSizeBytes must be greater than zero.");

        Name = name.Trim();
        if (!string.IsNullOrWhiteSpace(portalName))
            PortalName = portalName.Trim();
        if (portalUrl is not null)
            PortalUrl = string.IsNullOrWhiteSpace(portalUrl) ? null : portalUrl.Trim();
        if (imageType.HasValue)
            ImageType = imageType.Value;
        TargetDimensions = targetDimensions;
        OutputFormat = outputFormat;
        Quality = quality;
        MaxFileSizeBytes = maxFileSizeBytes;
        BackgroundColorHex = string.IsNullOrWhiteSpace(backgroundColorHex) ? null : backgroundColorHex.Trim();
        if (formattingDescription is not null)
            FormattingDescription = string.IsNullOrWhiteSpace(formattingDescription) ? null : formattingDescription.Trim();
        if (sourceUrl is not null)
            SourceUrl = string.IsNullOrWhiteSpace(sourceUrl) ? null : sourceUrl.Trim();
        MarkAsUpdated();
    }
}
