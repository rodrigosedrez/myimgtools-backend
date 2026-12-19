using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MainApi.Services;

public sealed record CatalogSyncBridgeResult(
    bool Succeeded,
    int StatusCode,
    JsonElement? Report,
    string? ErrorMessage = null);

public interface IPresetsCatalogBridgeClient
{
    Task<CatalogSyncBridgeResult> TriggerCatalogSyncAsync(
        string bearerToken,
        Guid? portalId = null,
        CancellationToken cancellationToken = default);
}

public sealed class PresetsCatalogBridgeClient : IPresetsCatalogBridgeClient
{
    private readonly HttpClient _httpClient;

    public PresetsCatalogBridgeClient(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        var baseUrl = configuration["PresetsCatalogApi:BaseUrl"]
            ?? configuration["Gateway:PresetsCatalogBaseUrl"]
            ?? "http://localhost:8081";
        _httpClient.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _httpClient.Timeout = TimeSpan.FromMinutes(3);
    }

    public async Task<CatalogSyncBridgeResult> TriggerCatalogSyncAsync(
        string bearerToken,
        Guid? portalId = null,
        CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 3;
        CatalogSyncBridgeResult? lastFailure = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new { portalId, autoPublish = true });
                using var request = new HttpRequestMessage(HttpMethod.Post, "ai/analyze")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    lastFailure = new CatalogSyncBridgeResult(
                        Succeeded: false,
                        StatusCode: (int)response.StatusCode,
                        Report: null,
                        ErrorMessage: $"PresetsCatalogApi retornou HTTP {(int)response.StatusCode}: {rawBody}");
                }
                else
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    return new CatalogSyncBridgeResult(
                        Succeeded: true,
                        StatusCode: (int)response.StatusCode,
                        Report: doc.RootElement.Clone());
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastFailure = new CatalogSyncBridgeResult(
                    Succeeded: false,
                    StatusCode: StatusCodes.Status502BadGateway,
                    Report: null,
                    ErrorMessage: $"Não foi possível conectar na PresetsCatalogApi (tentativa {attempt}/{maxAttempts}): {ex.Message}");
            }

            if (attempt < maxAttempts)
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
        }

        return lastFailure ?? new CatalogSyncBridgeResult(
            Succeeded: false,
            StatusCode: StatusCodes.Status502BadGateway,
            Report: null,
            ErrorMessage: "Não foi possível obter dados da PresetsCatalogApi após 3 tentativas.");
    }
}
