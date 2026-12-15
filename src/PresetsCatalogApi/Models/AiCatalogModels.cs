using Aplication.DTOs.Common;
using Domain.Enums;

namespace PresetsCatalogApi.Models;

public enum ProposalStatus
{
    Pending = 1,
    Approved = 2,
    Rejected = 3
}

public sealed class EcommercePortalTarget
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public EcommercePlatform Platform { get; set; } = EcommercePlatform.Custom;
    public string? ReferenceUrl { get; set; }
    public string? Notes { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? LastAnalyzedAtUtc { get; set; }
}

public sealed record CreatePortalRequest(
    string Name,
    EcommercePlatform Platform = EcommercePlatform.Custom,
    string? ReferenceUrl = null,
    string? Notes = null);

public sealed record UpdateAiConfigRequest(
    string? ApiKey = null,
    string? Model = null);

public sealed record AnalyzePortalsRequest(Guid? PortalId = null, bool AutoPublish = true);

public sealed record AiDiscoveredPreset(
    string Name,
    EcommercePlatform Platform,
    PresetImageType ImageType,
    DimensionsDto TargetDimensions,
    ImageFormat OutputFormat,
    int Quality,
    long? MaxFileSizeBytes,
    string? BackgroundColorHex,
    string? SourceUrl,
    string Summary);

public sealed record PortalAnalysisResult(
    Guid PortalId,
    string PortalName,
    bool Succeeded,
    int DiscoveredCount,
    int ProposalsCreated,
    IReadOnlyList<string> GroundingSources,
    string? ErrorMessage = null);

public sealed class PresetProposal
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid PortalId { get; init; }
    public string PortalName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public EcommercePlatform Platform { get; init; }
    public PresetImageType ImageType { get; init; } = PresetImageType.ProductMain;
    public DimensionsDto TargetDimensions { get; init; } = null!;
    public ImageFormat OutputFormat { get; init; }
    public int Quality { get; init; }
    public long? MaxFileSizeBytes { get; init; }
    public string? BackgroundColorHex { get; init; }
    public string? SourceUrl { get; init; }
    public string AiSummary { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public ProposalStatus Status { get; set; } = ProposalStatus.Pending;
    public DateTime DetectedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? ReviewedAtUtc { get; set; }
    public Guid? PublishedPresetId { get; set; }
}

public sealed record AiAnalysisRunReport(
    DateTime ExecutedAtUtc,
    string Provider,
    string Model,
    int PortalsAnalyzed,
    int TotalPresetsDiscovered,
    int NewProposalsCreated,
    IReadOnlyList<PortalAnalysisResult> PortalResults);
