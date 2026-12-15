using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AiImageStudioApi.Services;

public sealed record CloudflareAiImageResult(
    bool Succeeded,
    byte[]? ImageBytes,
    string ContentType,
    string ProviderLabel,
    string? ErrorMessage = null);

public interface ICloudflareWorkersAiImageService
{
    bool IsConfigured { get; }
    string ModelName { get; }
    Task<CloudflareAiImageResult> GenerateImageAsync(
        string prompt,
        int steps = 4,
        CancellationToken cancellationToken = default,
        string? modelOverride = null);
}

public sealed class CloudflareWorkersAiImageService : ICloudflareWorkersAiImageService
{
    private readonly HttpClient _httpClient;
    private readonly IAiStudioRuntimeConfig _config;

    public CloudflareWorkersAiImageService(HttpClient httpClient, IAiStudioRuntimeConfig config)
    {
        _httpClient = httpClient;
        _config = config;
    }

    public bool IsConfigured => _config.CloudflareAiConfigured;
    public string ModelName => _config.CloudflareAiImageModel;

    public async Task<CloudflareAiImageResult> GenerateImageAsync(
        string prompt,
        int steps = 4,
        CancellationToken cancellationToken = default,
        string? modelOverride = null)
    {
        if (!_config.CloudflareAiConfigured)
        {
            return new CloudflareAiImageResult(
                false, null, "image/jpeg", "Cloudflare Workers AI",
                "Cloudflare Workers AI não configurado (defina CLOUDFLARE_AI_WORKER_URL + CLOUDFLARE_AI_WORKER_API_KEY ou CLOUDFLARE_AI_API_TOKEN).");
        }

        var model = string.IsNullOrWhiteSpace(modelOverride) ? _config.CloudflareAiImageModel : modelOverride.Trim();
        var useCustomWorker = _config.CloudflareWorkerConfigured;
        var providerLabel = useCustomWorker
            ? $"Cloudflare Worker AI ({model})"
            : $"Cloudflare Workers AI ({model})";

        var url = useCustomWorker
            ? _config.CloudflareAiWorkerUrl
            : $"https://api.cloudflare.com/client/v4/accounts/{Uri.EscapeDataString(_config.CloudflareAiAccountId)}/ai/run/{model}";

        var bearerToken = useCustomWorker
            ? _config.CloudflareAiWorkerApiKey
            : _config.CloudflareAiApiToken;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            object payload = useCustomWorker
                ? new
                {
                    prompt = prompt.Trim(),
                    steps = Math.Clamp(steps, 1, 8),
                    model
                }
                : new
                {
                    prompt = prompt.Trim(),
                    steps = Math.Clamp(steps, 1, 8)
                };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using var resp = await _httpClient.SendAsync(req, cts.Token);
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(cts.Token);
                return new CloudflareAiImageResult(
                    false, null, "image/jpeg", providerLabel,
                    $"Cloudflare Workers AI retornou HTTP {(int)resp.StatusCode}: {errBody[..Math.Min(220, errBody.Length)]}");
            }

            // Alguns modelos Workers AI retornam bytes de imagem diretamente (image/png ou image/jpeg)
            if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                var raw = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                return raw.Length > 0
                    ? new CloudflareAiImageResult(true, raw, mediaType, providerLabel)
                    : new CloudflareAiImageResult(false, null, mediaType, providerLabel, "Resposta de imagem vazia.");
            }

            // FLUX.1 [schnell] retorna JSON: { "result": { "image": "<base64-jpeg>" }, "success": true }
            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            return ParseWorkersAiJsonResponse(json, providerLabel);
        }
        catch (Exception ex)
        {
            return new CloudflareAiImageResult(false, null, "image/jpeg", providerLabel, $"Falha na chamada Cloudflare Workers AI: {ex.Message}");
        }
    }

    public static CloudflareAiImageResult ParseWorkersAiJsonResponse(string json, string providerLabel)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("result", out var resultEl) &&
                resultEl.TryGetProperty("image", out var imgEl))
            {
                var b64 = imgEl.GetString();
                if (!string.IsNullOrWhiteSpace(b64))
                {
                    var bytes = Convert.FromBase64String(b64);
                    // Detecta PNG vs JPEG pelos magic bytes
                    var ct = bytes.Length > 4 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "image/png" : "image/jpeg";
                    return new CloudflareAiImageResult(true, bytes, ct, providerLabel);
                }
            }

            return new CloudflareAiImageResult(false, null, "image/jpeg", providerLabel, "JSON retornado pela Cloudflare sem campo result.image.");
        }
        catch (Exception ex)
        {
            return new CloudflareAiImageResult(false, null, "image/jpeg", providerLabel, $"Erro ao interpretar resposta Cloudflare Workers AI: {ex.Message}");
        }
    }
}
