using Microsoft.Extensions.Options;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IScheduleState
{
    bool Enabled { get; }
    int IntervalDays { get; }
    DateTime? NextRunUtc { get; }
}

public sealed class ScheduledAiCatalogSyncService : BackgroundService, IScheduleState
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AiCollectorOptions _options;
    private readonly IAiRuntimeConfig _aiConfig;
    private readonly ILogger<ScheduledAiCatalogSyncService> _logger;

    public bool Enabled => _options.EnableScheduledSync;
    public int IntervalDays => Math.Max(1, _options.SyncIntervalDays);
    public DateTime? NextRunUtc { get; private set; }

    public ScheduledAiCatalogSyncService(
        IServiceScopeFactory scopeFactory,
        IOptions<AiCollectorOptions> options,
        IAiRuntimeConfig aiConfig,
        ILogger<ScheduledAiCatalogSyncService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _aiConfig = aiConfig;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            _logger.LogInformation("Agendamento automático da coleta IA está desabilitado.");
            return;
        }

        var interval = TimeSpan.FromDays(IntervalDays);
        _logger.LogInformation(
            "Agendamento automático da coleta IA ativado: execução periódica a cada {Days} dia(s).",
            IntervalDays);

        if (_options.RunOnStartup)
        {
            await RunCollectionCycleAsync(stoppingToken);
        }

        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            NextRunUtc = DateTime.UtcNow.Add(interval);
            if (!await timer.WaitForNextTickAsync(stoppingToken))
                break;

            await RunCollectionCycleAsync(stoppingToken);
        }
    }

    private async Task RunCollectionCycleAsync(CancellationToken stoppingToken)
    {
        if (!_aiConfig.IsConfigured)
        {
            _logger.LogWarning("Coleta agendada ignorada: GEMINI_API_KEY ainda não configurada.");
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var orchestrator = scope.ServiceProvider.GetRequiredService<IAiCatalogOrchestrator>();
            var report = await orchestrator.AnalyzeAsync(portalId: null, autoPublish: true, stoppingToken);

            _logger.LogInformation(
                "Coleta automática (a cada {Days} dias) concluída: {Portals} portais, {Discovered} presets descobertos, {Proposals} novas propostas.",
                IntervalDays,
                report.PortalsAnalyzed,
                report.TotalPresetsDiscovered,
                report.NewProposalsCreated);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Erro durante a coleta agendada de presets pela IA.");
        }
    }
}
