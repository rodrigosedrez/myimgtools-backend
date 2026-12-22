using Microsoft.Extensions.Options;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IScheduleState
{
    bool Enabled { get; }
    int IntervalDays { get; }
    DateTime? NextRunUtc { get; }
    DateTime? LastRunUtc { get; }
    void MarkRunCompleted(DateTime utcNow);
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
    public DateTime? LastRunUtc { get; private set; }

    public void MarkRunCompleted(DateTime utcNow)
    {
        LastRunUtc = utcNow;
    }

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
        NextRunUtc = DateTime.UtcNow.Add(interval);
        _logger.LogInformation(
            "Agendamento automático da coleta IA ativado: execução periódica a cada {Days} dia(s).",
            IntervalDays);

        // Aguarda inicialização da MainApi e popula automaticamente caso o banco esteja vazio (com até 3 tentativas)
        await EnsureInitialCatalogPopulatedAsync(stoppingToken);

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

    private async Task EnsureInitialCatalogPopulatedAsync(CancellationToken stoppingToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 3), stoppingToken);
                using var scope = _scopeFactory.CreateScope();
                var mainApiClient = scope.ServiceProvider.GetRequiredService<IMainApiClient>();
                var existing = await mainApiClient.GetPresetsAsync(stoppingToken);
                if (existing.Count > 0)
                {
                    _logger.LogInformation("Catálogo já possui {Count} presets no banco de dados.", existing.Count);
                    return;
                }

                _logger.LogInformation("Banco de presets vazio — disparando carga inicial da PresetsCatalogApi (tentativa {Attempt}/{Max}).", attempt, maxAttempts);
                var orchestrator = scope.ServiceProvider.GetRequiredService<IAiCatalogOrchestrator>();
                var report = await orchestrator.AnalyzeAsync(portalId: null, autoPublish: true, stoppingToken);
                _logger.LogInformation("Carga inicial concluída: {Portals} portais, {Discovered} presets, {Proposals} publicados.",
                    report.PortalsAnalyzed, report.TotalPresetsDiscovered, report.NewProposalsCreated);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Falha na verificação/carga inicial de presets (tentativa {Attempt}/{Max}).", attempt, maxAttempts);
            }
        }
    }

    private async Task RunCollectionCycleAsync(CancellationToken stoppingToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<IAiCatalogOrchestrator>();
                var report = await orchestrator.AnalyzeAsync(portalId: null, autoPublish: true, stoppingToken);
                LastRunUtc = DateTime.UtcNow;

                _logger.LogInformation(
                    "Coleta automática (a cada {Days} dias) concluída: {Portals} portais, {Discovered} presets descobertos, {Proposals} novas propostas.",
                    IntervalDays,
                    report.PortalsAnalyzed,
                    report.TotalPresetsDiscovered,
                    report.NewProposalsCreated);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Erro durante a coleta agendada de presets (tentativa {Attempt}/{Max}).", attempt, maxAttempts);
                if (attempt < maxAttempts)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), stoppingToken);
            }
        }
    }
}
