using Aplication.DTOs.PlatformPresets;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IAiCatalogOrchestrator
{
    Task<AiAnalysisRunReport> AnalyzeAsync(Guid? portalId = null, bool autoPublish = true, CancellationToken cancellationToken = default);
    Task<PresetProposal?> ApproveProposalAsync(Guid proposalId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PresetProposal>> ApproveAllPendingAsync(Guid? portalId = null, CancellationToken cancellationToken = default);
    PresetProposal? RejectProposal(Guid proposalId);
}

public sealed class AiCatalogOrchestrator : IAiCatalogOrchestrator
{
    private readonly IPortalRegistry _portalRegistry;
    private readonly IAiPresetCollector _aiCollector;
    private readonly IMainApiClient _mainApiClient;
    private readonly IProposalStore _proposalStore;
    private readonly IAiRuntimeConfig _aiConfig;

    public AiCatalogOrchestrator(
        IPortalRegistry portalRegistry,
        IAiPresetCollector aiCollector,
        IMainApiClient mainApiClient,
        IProposalStore proposalStore,
        IAiRuntimeConfig aiConfig)
    {
        _portalRegistry = portalRegistry;
        _aiCollector = aiCollector;
        _mainApiClient = mainApiClient;
        _proposalStore = proposalStore;
        _aiConfig = aiConfig;
    }

    public async Task<AiAnalysisRunReport> AnalyzeAsync(Guid? portalId = null, bool autoPublish = true, CancellationToken cancellationToken = default)
    {
        var targets = portalId.HasValue
            ? (_portalRegistry.GetById(portalId.Value) is { } single ? [single] : Array.Empty<EcommercePortalTarget>())
            : _portalRegistry.GetAll().Where(p => p.Enabled).ToArray();

        IReadOnlyList<PlatformPresetResponse> existingPresets = [];
        try
        {
            existingPresets = await _mainApiClient.GetPresetsAsync(cancellationToken);
        }
        catch
        {
            // Se a MainApi estiver indisponível no momento da coleta, ainda geramos propostas normalmente
        }

        var portalResults = new List<PortalAnalysisResult>();
        var totalDiscovered = 0;
        var totalProposalsCreated = 0;

        foreach (var portal in targets)
        {
            var output = await _aiCollector.CollectForPortalAsync(portal, cancellationToken);
            portal.LastAnalyzedAtUtc = DateTime.UtcNow;

            if (!output.Succeeded)
            {
                portalResults.Add(new PortalAnalysisResult(
                    portal.Id,
                    portal.Name,
                    Succeeded: false,
                    DiscoveredCount: 0,
                    ProposalsCreated: 0,
                    GroundingSources: output.GroundingSources,
                    ErrorMessage: output.ErrorMessage));
                continue;
            }

            var createdForPortal = 0;
            totalDiscovered += output.Presets.Count;

            foreach (var preset in output.Presets)
            {
                var match = existingPresets.FirstOrDefault(p =>
                    p.Platform == preset.Platform &&
                    p.ImageType == preset.ImageType &&
                    string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase));

                string? reason = null;
                if (match is null)
                {
                    reason = $"Novo preset descoberto pela IA para {portal.Name}.";
                }
                else if (match.TargetDimensions.Width != preset.TargetDimensions.Width ||
                         match.TargetDimensions.Height != preset.TargetDimensions.Height)
                {
                    reason = $"Dimensão atualizada pela IA: atual {match.TargetDimensions.Width}x{match.TargetDimensions.Height} -> nova {preset.TargetDimensions.Width}x{preset.TargetDimensions.Height}.";
                }

                if (reason is null)
                    continue;

                var proposal = new PresetProposal
                {
                    PortalId = portal.Id,
                    PortalName = portal.Name,
                    Name = preset.Name,
                    Platform = preset.Platform,
                    ImageType = preset.ImageType,
                    TargetDimensions = preset.TargetDimensions,
                    OutputFormat = preset.OutputFormat,
                    Quality = preset.Quality,
                    MaxFileSizeBytes = preset.MaxFileSizeBytes,
                    BackgroundColorHex = preset.BackgroundColorHex,
                    SourceUrl = preset.SourceUrl,
                    AiSummary = preset.Summary,
                    Reason = reason
                };

                if (_proposalStore.TryAddIfNotDuplicate(proposal))
                {
                    if (autoPublish)
                    {
                        var createRequest = new CreatePlatformPresetRequest(
                            Name: proposal.Name,
                            Platform: proposal.Platform,
                            TargetDimensions: proposal.TargetDimensions,
                            OutputFormat: proposal.OutputFormat,
                            Quality: proposal.Quality,
                            MaxFileSizeBytes: proposal.MaxFileSizeBytes,
                            BackgroundColorHex: proposal.BackgroundColorHex,
                            IsSystemDefault: true,
                            ImageType: proposal.ImageType,
                            PortalName: proposal.PortalName,
                            PortalUrl: portal.ReferenceUrl ?? proposal.SourceUrl,
                            FormattingDescription: proposal.AiSummary,
                            SourceUrl: proposal.SourceUrl);

                        PlatformPresetResponse? created = null;
                        for (var pubAttempt = 1; pubAttempt <= 3; pubAttempt++)
                        {
                            try
                            {
                                created = await _mainApiClient.CreateSystemPresetAsync(createRequest, cancellationToken);
                                break;
                            }
                            catch when (pubAttempt < 3 && !cancellationToken.IsCancellationRequested)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(500 * pubAttempt), cancellationToken);
                            }
                            catch
                            {
                                // Mantém proposta pendente se a publicação falhar após 3 tentativas
                            }
                        }

                        if (created is not null)
                        {
                            proposal.Status = ProposalStatus.Approved;
                            proposal.ReviewedAtUtc = DateTime.UtcNow;
                            proposal.PublishedPresetId = created.Id;
                        }
                    }

                    createdForPortal++;
                    totalProposalsCreated++;
                }
            }

            portalResults.Add(new PortalAnalysisResult(
                portal.Id,
                portal.Name,
                Succeeded: true,
                DiscoveredCount: output.Presets.Count,
                ProposalsCreated: createdForPortal,
                GroundingSources: output.GroundingSources,
                ErrorMessage: output.ErrorMessage));
        }

        var report = new AiAnalysisRunReport(
            ExecutedAtUtc: DateTime.UtcNow,
            Provider: _aiConfig.Provider,
            Model: _aiConfig.Model,
            PortalsAnalyzed: targets.Length,
            TotalPresetsDiscovered: totalDiscovered,
            NewProposalsCreated: totalProposalsCreated,
            PortalResults: portalResults);

        _proposalStore.SaveLastReport(report);
        return report;
    }

    public async Task<PresetProposal?> ApproveProposalAsync(Guid proposalId, CancellationToken cancellationToken = default)
    {
        var proposal = _proposalStore.GetById(proposalId);
        if (proposal is null)
            return null;

        if (proposal.Status != ProposalStatus.Pending)
            return proposal;

        var portal = _portalRegistry.GetById(proposal.PortalId);

        var request = new CreatePlatformPresetRequest(
            Name: proposal.Name,
            Platform: proposal.Platform,
            TargetDimensions: proposal.TargetDimensions,
            OutputFormat: proposal.OutputFormat,
            Quality: proposal.Quality,
            MaxFileSizeBytes: proposal.MaxFileSizeBytes,
            BackgroundColorHex: proposal.BackgroundColorHex,
            IsSystemDefault: true,
            ImageType: proposal.ImageType,
            PortalName: proposal.PortalName,
            PortalUrl: portal?.ReferenceUrl ?? proposal.SourceUrl,
            FormattingDescription: proposal.AiSummary,
            SourceUrl: proposal.SourceUrl);

        var created = await _mainApiClient.CreateSystemPresetAsync(request, cancellationToken);

        proposal.Status = ProposalStatus.Approved;
        proposal.ReviewedAtUtc = DateTime.UtcNow;
        proposal.PublishedPresetId = created.Id;

        return proposal;
    }

    public async Task<IReadOnlyList<PresetProposal>> ApproveAllPendingAsync(
        Guid? portalId = null,
        CancellationToken cancellationToken = default)
    {
        var pending = _proposalStore.GetAll(ProposalStatus.Pending)
            .Where(p => !portalId.HasValue || p.PortalId == portalId.Value)
            .ToList();

        var approved = new List<PresetProposal>();
        foreach (var proposal in pending)
        {
            var result = await ApproveProposalAsync(proposal.Id, cancellationToken);
            if (result is not null)
                approved.Add(result);
        }

        return approved;
    }

    public PresetProposal? RejectProposal(Guid proposalId)
    {
        var proposal = _proposalStore.GetById(proposalId);
        if (proposal is null)
            return null;

        if (proposal.Status == ProposalStatus.Pending)
        {
            proposal.Status = ProposalStatus.Rejected;
            proposal.ReviewedAtUtc = DateTime.UtcNow;
        }

        return proposal;
    }
}
