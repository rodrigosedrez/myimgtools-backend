using System.Text.Json;

namespace AiImageStudioApi.Services;

public sealed record StockGalleryHealthSnapshot(
    bool Available,
    bool Configured,
    DateTime? LastCheckedAtUtc,
    DateTime? NextCheckAtUtc,
    string? LastError);

public interface IStockGalleryHealthMonitor
{
    StockGalleryHealthSnapshot GetSnapshot();
    void MarkAvailable();
    void MarkUnavailable(string reason);
    Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Monitora a saúde da API externa de imagens (Pixabay).
/// - Faz uma checagem inicial na subida do serviço.
/// - Caso a API falhe (na inicialização ou durante uma busca real), marca como indisponível
///   (ocultando o botão Galeria no front-end) e passa a verificar de 1 em 1 hora até ficar UP novamente.
/// </summary>
public sealed class StockGalleryHealthMonitor : BackgroundService, IStockGalleryHealthMonitor
{
    private static readonly TimeSpan RecoveryCheckInterval = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAiStudioRuntimeConfig _config;
    private readonly ILogger<StockGalleryHealthMonitor> _logger;

    private bool _available;
    private DateTime? _lastCheckedAtUtc;
    private DateTime? _nextCheckAtUtc;
    private string? _lastError;

    public StockGalleryHealthMonitor(
        IHttpClientFactory httpClientFactory,
        IAiStudioRuntimeConfig config,
        ILogger<StockGalleryHealthMonitor> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
        _available = config.PixabayConfigured;
    }

    public StockGalleryHealthSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new StockGalleryHealthSnapshot(
                Available: _available && _config.PixabayConfigured,
                Configured: _config.PixabayConfigured,
                LastCheckedAtUtc: _lastCheckedAtUtc,
                NextCheckAtUtc: _nextCheckAtUtc,
                LastError: _lastError);
        }
    }

    public void MarkAvailable()
    {
        lock (_lock)
        {
            var wasDown = !_available;
            _available = _config.PixabayConfigured;
            _lastCheckedAtUtc = DateTime.UtcNow;
            _nextCheckAtUtc = null;
            _lastError = null;
            if (wasDown && _available)
            {
                _logger.LogInformation("StockGalleryHealthMonitor: API externa de imagens voltou a ficar disponível (UP).");
            }
        }
    }

    public void MarkUnavailable(string reason)
    {
        lock (_lock)
        {
            var wasUp = _available;
            _available = false;
            _lastCheckedAtUtc = DateTime.UtcNow;
            _nextCheckAtUtc = DateTime.UtcNow.Add(RecoveryCheckInterval);
            _lastError = reason;
            if (wasUp)
            {
                _logger.LogWarning(
                    "StockGalleryHealthMonitor: API externa marcada como indisponível ({Reason}). Próxima verificação automática em 1 hora ({NextUtc:u}).",
                    reason, _nextCheckAtUtc);
            }
        }
    }

    public async Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.PixabayConfigured)
        {
            MarkUnavailable("PIXABAY_API_KEY não configurada.");
            return false;
        }

        try
        {
            var client = _httpClientFactory.CreateClient("StockGalleryHealth");
            var url = $"https://pixabay.com/api/?key={Uri.EscapeDataString(_config.PixabayApiKey)}&q=design&per_page=3&safesearch=true";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("MyImgTools/1.0");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                MarkUnavailable($"HTTP {(int)resp.StatusCode} na verificação da API externa.");
                return false;
            }

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
            {
                MarkUnavailable("Resposta inesperada da API externa.");
                return false;
            }

            MarkAvailable();
            return true;
        }
        catch (Exception ex)
        {
            MarkUnavailable($"Falha de conectividade: {ex.Message}");
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 1. Checagem inicial logo após subir o container
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        await ProbeNowAsync(stoppingToken);

        // 2. Loop de monitoramento: quando offline, verifica exatamente de 1 em 1 hora até voltar UP
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            bool shouldProbe = false;
            lock (_lock)
            {
                if (!_available && _config.PixabayConfigured &&
                    (_nextCheckAtUtc is null || DateTime.UtcNow >= _nextCheckAtUtc.Value))
                {
                    shouldProbe = true;
                }
            }

            if (shouldProbe)
            {
                _logger.LogInformation("StockGalleryHealthMonitor: Executando verificação horária de recuperação da API externa...");
                await ProbeNowAsync(stoppingToken);
            }
        }
    }
}
