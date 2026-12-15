using System.Collections.Concurrent;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IProposalStore
{
    IReadOnlyList<PresetProposal> GetAll(ProposalStatus? status = null);
    PresetProposal? GetById(Guid id);
    bool TryAddIfNotDuplicate(PresetProposal proposal);
    AiAnalysisRunReport? LastReport { get; }
    void SaveLastReport(AiAnalysisRunReport report);
}

public sealed class ProposalStore : IProposalStore
{
    private readonly ConcurrentDictionary<Guid, PresetProposal> _proposals = new();
    private AiAnalysisRunReport? _lastReport;

    public AiAnalysisRunReport? LastReport => _lastReport;

    public void SaveLastReport(AiAnalysisRunReport report) => _lastReport = report;

    public IReadOnlyList<PresetProposal> GetAll(ProposalStatus? status = null)
    {
        var query = _proposals.Values.AsEnumerable();
        if (status.HasValue)
            query = query.Where(p => p.Status == status.Value);

        return query.OrderByDescending(p => p.DetectedAtUtc).ToList();
    }

    public PresetProposal? GetById(Guid id) =>
        _proposals.TryGetValue(id, out var proposal) ? proposal : null;

    public bool TryAddIfNotDuplicate(PresetProposal proposal)
    {
        var exists = _proposals.Values.Any(p =>
            p.Status == ProposalStatus.Pending &&
            p.Platform == proposal.Platform &&
            p.ImageType == proposal.ImageType &&
            string.Equals(p.Name, proposal.Name, StringComparison.OrdinalIgnoreCase) &&
            p.TargetDimensions.Width == proposal.TargetDimensions.Width &&
            p.TargetDimensions.Height == proposal.TargetDimensions.Height);

        if (exists)
            return false;

        return _proposals.TryAdd(proposal.Id, proposal);
    }
}
