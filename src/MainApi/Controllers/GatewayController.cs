using System.Net.Http.Headers;
using System.Text.Json;
using Aplication.Caching;
using MainApi.Messaging;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/gateway")]
public class GatewayController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly GatewayOptions _options;
    private readonly IRedisCacheService _cache;
    private readonly IRabbitMqJobQueueService _rabbitMq;
    private readonly IPortalAdminSettingsService? _adminSettings;

    public GatewayController(
        IHttpClientFactory httpClientFactory,
        IOptions<GatewayOptions> options,
        IRedisCacheService cache,
        IRabbitMqJobQueueService rabbitMq,
        IPortalAdminSettingsService? adminSettings = null)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _cache = cache;
        _rabbitMq = rabbitMq;
        _adminSettings = adminSettings;
    }

    // Health público mínimo (não expõe topologia interna, buckets nem portas)
    [HttpGet("health")]
    [AllowAnonymous]
    public IActionResult PublicHealth()
    {
        return Ok(new
        {
            gateway = "MainApi",
            apiVersion = "v1",
            status = "Healthy",
            timestampUtc = DateTime.UtcNow
        });
    }

    // Diagnóstico detalhado restrito ao Administrador autenticado (escopo users.manage)
    [HttpGet("health/details")]
    [Authorize(Policy = OAuth2Scopes.UsersManage)]
    public async Task<IActionResult> DetailedHealth(CancellationToken ct)
    {
        var redisTask = _cache.GetStatusAsync(ct);
        var rabbitTask = _rabbitMq.GetStatusAsync(ct);
        var catalogTask = ProbeServiceAsync(_options.PresetsCatalogBaseUrl, "/api/v1/health", ct);
        var mediaTask = ProbeServiceAsync(_options.MediaProcessorBaseUrl, "/api/v1/health", ct);
        var aiTask = ProbeServiceAsync(_options.AiImageStudioBaseUrl, "/api/v1/health", ct);
        var converterTask = ProbeServiceAsync(_options.ImageConverterBaseUrl, "/api/v1/health", ct);

        await Task.WhenAll(redisTask, rabbitTask, catalogTask, mediaTask, aiTask, converterTask);

        return Ok(new
        {
            gateway = "MainApi (Single Entrypoint & Unified Studio)",
            apiVersion = "v1",
            status = "Healthy",
            timestampUtc = DateTime.UtcNow,
            redis = redisTask.Result,
            rabbitmq = rabbitTask.Result,
            services = new
            {
                presetsCatalog = catalogTask.Result,
                mediaProcessor = mediaTask.Result,
                aiImageStudio = aiTask.Result,
                imageConverter = converterTask.Result
            }
        });
    }

    // Limpa cache Redis (requer usuário autenticado com escopo presets.write)
    [HttpDelete("cache")]
    [Authorize(Policy = "presets.write")]
    public async Task<IActionResult> ClearCache([FromQuery] string prefix = "presets:", CancellationToken ct = default)
    {
        await _cache.RemoveByPrefixAsync(prefix, ct);
        return Ok(new { clearedPrefix = prefix, timestampUtc = DateTime.UtcNow });
    }

    // Proxy seguro para PresetsCatalogApi (restrito ao Administrador — escopo users.manage)
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE")]
    [Route("catalog/{**downstreamPath}")]
    [Authorize(Policy = OAuth2Scopes.UsersManage)]
    [DisableRequestSizeLimit]
    public Task ProxyCatalog(string downstreamPath, CancellationToken ct) =>
        ForwardAsync(_options.PresetsCatalogBaseUrl, $"/api/v1/{downstreamPath}", ct);

    // Proxy seguro para MediaProcessorApi (exige autenticação JWT na borda do Gateway)
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE")]
    [Route("media/{**downstreamPath}")]
    [Authorize]
    [DisableRequestSizeLimit]
    public Task ProxyMedia(string downstreamPath, CancellationToken ct) =>
        ForwardAsync(_options.MediaProcessorBaseUrl, $"/api/v1/{downstreamPath}", ct);

    // Consulta pública de Elementos & Galeria gratuita (Pixabay) — evita falha 401 ao navegar elementos com sessão expirada
    [HttpGet("ai/ai/stock-gallery")]
    [AllowAnonymous]
    public Task ProxyAiStockGallerySearch(CancellationToken ct) =>
        ForwardAsync(_options.AiImageStudioBaseUrl, "/api/v1/ai/stock-gallery", ct);

    [HttpGet("ai/ai/stock-gallery/status")]
    [AllowAnonymous]
    public Task ProxyAiStockGalleryStatus(CancellationToken ct) =>
        ForwardAsync(_options.AiImageStudioBaseUrl, "/api/v1/ai/stock-gallery/status", ct);

    // Proxy seguro para AiImageStudioApi (exige autenticação JWT na borda do Gateway)
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE")]
    [Route("ai/{**downstreamPath}")]
    [Authorize]
    [DisableRequestSizeLimit]
    public Task ProxyAiStudio(string downstreamPath, CancellationToken ct) =>
        ForwardAsync(_options.AiImageStudioBaseUrl, $"/api/v1/{downstreamPath}", ct);

    // Proxy seguro para ImageConverterApi (exige autenticação JWT na borda do Gateway)
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE")]
    [Route("converter/{**downstreamPath}")]
    [Authorize]
    [DisableRequestSizeLimit]
    public Task ProxyImageConverter(string downstreamPath, CancellationToken ct) =>
        ForwardAsync(_options.ImageConverterBaseUrl, $"/api/v1/{downstreamPath}", ct);

    private async Task ForwardAsync(string baseUrl, string path, CancellationToken ct)
    {
        var targetUri = $"{baseUrl.TrimEnd('/')}{path}{Request.QueryString}";
        var client = _httpClientFactory.CreateClient("GatewayClient");

        using var upstreamReq = new HttpRequestMessage(new HttpMethod(Request.Method), targetUri);

        // Encaminha Authorization Bearer JWT, Accept e headers customizados
        if (Request.Headers.TryGetValue("Authorization", out var auth))
            upstreamReq.Headers.TryAddWithoutValidation("Authorization", auth.ToArray());

        if (Request.Headers.TryGetValue("Accept", out var accept))
            upstreamReq.Headers.TryAddWithoutValidation("Accept", accept.ToArray());

        // Encaminha as IAs configuradas pelo Administrador em tempo real para o AiImageStudioApi
        if (_adminSettings is not null &&
            string.Equals(baseUrl, _options.AiImageStudioBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            var ai = _adminSettings.GetCurrent().AiAssignments;
            if (ai.TryGetValue("background_removal", out var bgAi) && !string.IsNullOrWhiteSpace(bgAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-BgRemoval", bgAi);
            if (ai.TryGetValue("image_generation", out var imgAi) && !string.IsNullOrWhiteSpace(imgAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-Image", imgAi);
            if (ai.TryGetValue("contextual_scene", out var sceneAi) && !string.IsNullOrWhiteSpace(sceneAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-Scene", sceneAi);
            if (ai.TryGetValue("flyer_planning", out var flyerAi) && !string.IsNullOrWhiteSpace(flyerAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-FlyerPlan", flyerAi);
            if (ai.TryGetValue("audio_tts", out var ttsAi) && !string.IsNullOrWhiteSpace(ttsAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-Tts", ttsAi);
            if (ai.TryGetValue("video_generation", out var vidAi) && !string.IsNullOrWhiteSpace(vidAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-Video", vidAi);
            if (ai.TryGetValue("ecommerce_product_shot", out var ecomAi) && !string.IsNullOrWhiteSpace(ecomAi))
                upstreamReq.Headers.TryAddWithoutValidation("X-Portal-Ai-Ecommerce", ecomAi);
        }

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var multipart = new MultipartFormDataContent();

            foreach (var field in form)
            {
                foreach (var val in field.Value)
                {
                    multipart.Add(new StringContent(val ?? string.Empty), field.Key);
                }
            }

            foreach (var file in form.Files)
            {
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, ct);
                var fileContent = new ByteArrayContent(ms.ToArray());
                fileContent.Headers.ContentType = new MediaTypeHeaderValue(
                    string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);
                multipart.Add(fileContent, file.Name, file.FileName);
            }

            upstreamReq.Content = multipart;
        }
        else if (Request.ContentLength > 0 || Request.Headers.ContainsKey("Transfer-Encoding") || (!HttpMethods.IsGet(Request.Method) && !HttpMethods.IsDelete(Request.Method)))
        {
            using var bodyBuffer = new MemoryStream();
            await Request.Body.CopyToAsync(bodyBuffer, ct);
            var bodyBytes = bodyBuffer.ToArray();

            var content = new ByteArrayContent(bodyBytes);
            if (!string.IsNullOrWhiteSpace(Request.ContentType))
                content.Headers.TryAddWithoutValidation("Content-Type", Request.ContentType);

            upstreamReq.Content = content;
        }

        try
        {
            using var upstreamRes = await client.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct);

            Response.StatusCode = (int)upstreamRes.StatusCode;

            foreach (var header in upstreamRes.Headers)
            {
                if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Server", StringComparison.OrdinalIgnoreCase))
                    Response.Headers[header.Key] = header.Value.ToArray();
            }

            foreach (var header in upstreamRes.Content.Headers)
            {
                if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    Response.Headers[header.Key] = header.Value.ToArray();
            }

            await upstreamRes.Content.CopyToAsync(Response.Body, ct);
        }
        catch
        {
            Response.StatusCode = StatusCodes.Status502BadGateway;
            Response.ContentType = "application/json; charset=utf-8";
            await Response.WriteAsync(JsonSerializer.Serialize(new
            {
                message = "Serviço interno temporariamente indisponível."
            }), ct);
        }
    }

    private async Task<object> ProbeServiceAsync(string baseUrl, string path, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("GatewayProbe");
            using var res = await client.GetAsync($"{baseUrl.TrimEnd('/')}{path}", ct);
            var raw = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
                return new { online = false, statusCode = (int)res.StatusCode };

            using var doc = JsonDocument.Parse(raw);
            return new { online = true, details = doc.RootElement.Clone() };
        }
        catch (Exception ex)
        {
            return new { online = false, error = ex.Message };
        }
    }
}
