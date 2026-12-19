using System.Text;
using System.Text.Json;
using Aplication.DTOs.Common;
using Domain.Enums;
using Microsoft.Extensions.Options;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public sealed record AiPortalCollectionOutput(
    bool Succeeded,
    IReadOnlyList<AiDiscoveredPreset> Presets,
    IReadOnlyList<string> GroundingSources,
    string? ErrorMessage = null);

public interface IAiRuntimeConfig
{
    string Provider { get; }
    string Model { get; }
    string ApiKey { get; }
    bool IsConfigured { get; }
    void Update(string? apiKey, string? model);
}

public sealed class AiRuntimeConfig : IAiRuntimeConfig
{
    private readonly object _lock = new();
    private string _model;
    private string _apiKey;

    public string Provider { get; }

    public AiRuntimeConfig(IOptions<AiCollectorOptions> options)
    {
        Provider = options.Value.Provider;
        _model = options.Value.Model;
        _apiKey = options.Value.ApiKey;
    }

    public string Model { get { lock (_lock) return _model; } }
    public string ApiKey { get { lock (_lock) return _apiKey; } }
    public bool IsConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_apiKey); } }

    public void Update(string? apiKey, string? model)
    {
        lock (_lock)
        {
            if (apiKey is not null)
                _apiKey = apiKey.Trim();

            if (!string.IsNullOrWhiteSpace(model))
                _model = model.Trim();
        }
    }
}

public interface IAiPresetCollector
{
    Task<AiPortalCollectionOutput> CollectForPortalAsync(
        EcommercePortalTarget portal,
        CancellationToken cancellationToken = default);
}

public sealed class GeminiAiPresetCollector : IAiPresetCollector
{
    private readonly HttpClient _httpClient;
    private readonly IAiRuntimeConfig _config;

    public GeminiAiPresetCollector(HttpClient httpClient, IAiRuntimeConfig config)
    {
        _httpClient = httpClient;
        _config = config;
        _httpClient.Timeout = TimeSpan.FromSeconds(45);
    }

    public async Task<AiPortalCollectionOutput> CollectForPortalAsync(
        EcommercePortalTarget portal,
        CancellationToken cancellationToken = default)
    {
        if (!_config.IsConfigured)
        {
            var fallbackPresets = BuildFallbackPresetsForPortal(portal);
            var fallbackSources = string.IsNullOrWhiteSpace(portal.ReferenceUrl)
                ? Array.Empty<string>()
                : new[] { portal.ReferenceUrl };

            return new AiPortalCollectionOutput(
                Succeeded: true,
                Presets: fallbackPresets,
                GroundingSources: fallbackSources,
                ErrorMessage: "Coletado via catálogo interno da Minimal API (informe GEMINI_API_KEY para busca web em tempo real com IA).");
        }

        var prompt = BuildPrompt(portal);
        var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{_config.Model}:generateContent?key={Uri.EscapeDataString(_config.ApiKey)}";

        var payload = new
        {
            contents = new[]
            {
                new
                {
                    parts = new[] { new { text = prompt } }
                }
            },
            tools = new object[]
            {
                new { google_search = new { } }
            },
            generationConfig = new
            {
                temperature = 0.1
            }
        };

        const int maxAttempts = 3;
        string? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(endpoint, content, cancellationToken);
                var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    var parsed = ParseGeminiResponse(rawBody, portal);
                    if (parsed.Succeeded && parsed.Presets.Count > 0)
                        return parsed;

                    lastError = parsed.ErrorMessage ?? "Resposta sem presets válidos.";
                }
                else
                {
                    lastError = $"API Gemini retornou HTTP {(int)response.StatusCode}: {Truncate(rawBody, 220)}";
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = $"Erro ao consultar IA para '{portal.Name}' (tentativa {attempt}/{maxAttempts}): {ex.Message}";
            }

            if (attempt < maxAttempts)
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
        }

        // Após 3 tentativas sem sucesso na IA externa, utiliza o catálogo oficial interno do portal
        var curatedPresets = BuildFallbackPresetsForPortal(portal);
        var curatedSources = string.IsNullOrWhiteSpace(portal.ReferenceUrl)
            ? Array.Empty<string>()
            : new[] { portal.ReferenceUrl };

        return new AiPortalCollectionOutput(
            Succeeded: true,
            Presets: curatedPresets,
            GroundingSources: curatedSources,
            ErrorMessage: $"Fallback oficial aplicado após {maxAttempts} tentativas ({lastError}).");
    }

    public static IReadOnlyList<AiDiscoveredPreset> BuildFallbackPresetsForPortal(EcommercePortalTarget portal)
    {
        var url = portal.ReferenceUrl;

        return portal.Platform switch
        {
            EcommercePlatform.MercadoLivre =>
            [
                new($"{portal.Name} — Foto Principal", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(1200, 1200), ImageFormat.WebP, 90, 2_000_000, "#FFFFFF", url, "Foto principal do anúncio em 1:1 com fundo branco puro (#FFFFFF) e resolução ideal para ativar o zoom."),
                new($"{portal.Name} — Galeria Zoom HD", portal.Platform, PresetImageType.ProductGallery, new DimensionsDto(1920, 1920), ImageFormat.Jpeg, 90, 10_000_000, "#FFFFFF", url, "Fotos secundárias em alta resolução para galeria do anúncio e zoom detalhado."),
                new($"{portal.Name} — Thumbnail Listagem", portal.Platform, PresetImageType.Thumbnail, new DimensionsDto(500, 500), ImageFormat.WebP, 85, 1_000_000, "#FFFFFF", url, "Miniatura otimizada para carregamento rápido nos resultados de busca."),
                new($"{portal.Name} — Banner Loja", portal.Platform, PresetImageType.StoreBanner, new DimensionsDto(1600, 400), ImageFormat.WebP, 85, 2_000_000, null, url, "Banner horizontal panorâmico para topo da loja oficial."),
                new($"{portal.Name} — Capa Vídeo (Clips)", portal.Platform, PresetImageType.VideoCover, new DimensionsDto(1080, 1920), ImageFormat.WebP, 85, 2_000_000, null, url, "Thumbnail vertical 9:16 extraída do vídeo para capa de Clips.")
            ],
            EcommercePlatform.Shopee =>
            [
                new($"{portal.Name} — Capa Produto", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(1024, 1024), ImageFormat.WebP, 85, 2_000_000, "#FFFFFF", url, "Capa quadrada 1:1 padronizada para destaque do produto na Shopee."),
                new($"{portal.Name} — Galeria Produto", portal.Platform, PresetImageType.ProductGallery, new DimensionsDto(1024, 1024), ImageFormat.Jpeg, 85, 2_000_000, null, url, "Imagens complementares do produto para carrossel da Shopee."),
                new($"{portal.Name} — Banner Loja", portal.Platform, PresetImageType.StoreBanner, new DimensionsDto(1200, 600), ImageFormat.WebP, 85, 2_000_000, null, url, "Banner promocional horizontal 2:1 para vitrine da loja."),
                new($"{portal.Name} — Logo Loja", portal.Platform, PresetImageType.StoreLogo, new DimensionsDto(300, 300), ImageFormat.Png, 90, 1_000_000, null, url, "Logotipo quadrado da loja em PNG com suporte a transparência."),
                new($"{portal.Name} — Capa Vídeo", portal.Platform, PresetImageType.VideoCover, new DimensionsDto(720, 1280), ImageFormat.WebP, 85, 2_000_000, null, url, "Capa vertical 9:16 gerada a partir de frame de vídeo para Shopee Vídeo.")
            ],
            EcommercePlatform.Amazon =>
            [
                new($"{portal.Name} — Produto HD", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(2000, 2000), ImageFormat.Jpeg, 92, 5_000_000, "#FFFFFF", url, "Imagem principal obrigatória em fundo branco puro (#FFFFFF) com produto ocupando 85% do quadro e zoom HD."),
                new($"{portal.Name} — Galeria Secundária", portal.Platform, PresetImageType.ProductGallery, new DimensionsDto(1500, 1500), ImageFormat.Jpeg, 90, 5_000_000, null, url, "Fotos ambientadas e infográficos em alta resolução para galeria de produto."),
                new($"{portal.Name} — Banner Brand Store", portal.Platform, PresetImageType.StoreBanner, new DimensionsDto(3000, 600), ImageFormat.Jpeg, 90, 5_000_000, null, url, "Banner hero panorâmico para cabeçalho da Amazon Brand Store."),
                new($"{portal.Name} — Banner Mobile", portal.Platform, PresetImageType.MobileBanner, new DimensionsDto(600, 450), ImageFormat.Jpeg, 85, 2_000_000, null, url, "Banner adaptado para exibição em dispositivos móveis no app Amazon.")
            ],
            EcommercePlatform.Magalu =>
            [
                new($"{portal.Name} — Vitrine Principal", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(1000, 1000), ImageFormat.WebP, 85, 2_000_000, "#FFFFFF", url, "Foto principal 1:1 com fundo branco para publicação na vitrine do Magalu."),
                new($"{portal.Name} — Galeria Produto", portal.Platform, PresetImageType.ProductGallery, new DimensionsDto(1000, 1000), ImageFormat.Jpeg, 85, 2_000_000, null, url, "Fotos secundárias de detalhes do produto para galeria Magalu."),
                new($"{portal.Name} — Thumbnail", portal.Platform, PresetImageType.Thumbnail, new DimensionsDto(500, 500), ImageFormat.WebP, 80, 1_000_000, "#FFFFFF", url, "Miniatura quadrada leve para listagens e vitrines recomendadas.")
            ],
            EcommercePlatform.Shopify =>
            [
                new($"{portal.Name} — Quadrado HD", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(2048, 2048), ImageFormat.WebP, 90, 4_000_000, null, url, "Foto principal em alta definição recomendada para temas modernos com zoom."),
                new($"{portal.Name} — Thumbnail Coleção", portal.Platform, PresetImageType.Thumbnail, new DimensionsDto(600, 600), ImageFormat.WebP, 85, 1_000_000, null, url, "Miniatura otimizada em WebP para grades de coleções e busca."),
                new($"{portal.Name} — Banner Hero Desktop", portal.Platform, PresetImageType.StoreBanner, new DimensionsDto(1920, 1080), ImageFormat.WebP, 85, 3_000_000, null, url, "Banner full-width 16:9 para destaque principal na home desktop."),
                new($"{portal.Name} — Banner Mobile", portal.Platform, PresetImageType.MobileBanner, new DimensionsDto(800, 800), ImageFormat.WebP, 85, 1_500_000, null, url, "Banner quadrado otimizado para visualização mobile.")
            ],
            EcommercePlatform.WooCommerce =>
            [
                new($"{portal.Name} — Catálogo Principal", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(800, 800), ImageFormat.WebP, 85, 1_500_000, null, url, "Imagem padrão de página de produto para lojas WooCommerce."),
                new($"{portal.Name} — Thumbnail Galeria", portal.Platform, PresetImageType.Thumbnail, new DimensionsDto(300, 300), ImageFormat.WebP, 80, 500_000, null, url, "Miniatura leve de galeria e listagem de categorias.")
            ],
            _ =>
            [
                new($"{portal.Name} — Foto Principal", portal.Platform, PresetImageType.ProductMain, new DimensionsDto(1200, 1200), ImageFormat.WebP, 90, 2_000_000, "#FFFFFF", url, $"Foto principal padrão 1:1 para publicação de produto em {portal.Name}."),
                new($"{portal.Name} — Galeria Produto", portal.Platform, PresetImageType.ProductGallery, new DimensionsDto(1500, 1500), ImageFormat.Jpeg, 88, 4_000_000, null, url, $"Imagem secundária em alta resolução para galeria em {portal.Name}."),
                new($"{portal.Name} — Thumbnail", portal.Platform, PresetImageType.Thumbnail, new DimensionsDto(500, 500), ImageFormat.WebP, 85, 1_000_000, "#FFFFFF", url, $"Miniatura otimizada para listagem em {portal.Name}."),
                new($"{portal.Name} — Banner Loja", portal.Platform, PresetImageType.StoreBanner, new DimensionsDto(1600, 500), ImageFormat.WebP, 85, 2_000_000, null, url, $"Banner horizontal de vitrine em {portal.Name}.")
            ]
        };
    }

    public static AiPortalCollectionOutput ParseGeminiResponse(string rawJson, EcommercePortalTarget portal)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
        {
            return new AiPortalCollectionOutput(false, [], [], "A IA não retornou candidatos de resposta.");
        }

        var firstCandidate = candidates[0];
        var groundingSources = ExtractGroundingUrls(firstCandidate);

        var textBuilder = new StringBuilder();
        if (firstCandidate.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textEl))
                    textBuilder.AppendLine(textEl.GetString());
            }
        }

        var extractedJson = ExtractJsonArray(textBuilder.ToString());
        if (string.IsNullOrWhiteSpace(extractedJson))
        {
            return new AiPortalCollectionOutput(
                false,
                [],
                groundingSources,
                "A resposta da IA não continha um array JSON válido de presets.");
        }

        using var presetDoc = JsonDocument.Parse(extractedJson);
        if (presetDoc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return new AiPortalCollectionOutput(false, [], groundingSources, "Formato JSON inesperado retornado pela IA.");
        }

        var presets = new List<AiDiscoveredPreset>();
        foreach (var item in presetDoc.RootElement.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
            var width = item.TryGetProperty("width", out var w) && w.TryGetInt32(out var wVal) ? wVal : 0;
            var height = item.TryGetProperty("height", out var h) && h.TryGetInt32(out var hVal) ? hVal : 0;

            if (string.IsNullOrWhiteSpace(name) || width <= 0 || height <= 0)
                continue;

            var formatRaw = item.TryGetProperty("outputFormat", out var f) ? f.GetString() : "WebP";
            var format = ParseImageFormat(formatRaw);

            var imageTypeRaw = item.TryGetProperty("imageType", out var it) ? it.GetString() : "ProductMain";
            var imageType = ParseImageType(imageTypeRaw);

            var quality = item.TryGetProperty("quality", out var q) && q.TryGetInt32(out var qVal)
                ? Math.Clamp(qVal, 1, 100)
                : 85;

            long? maxBytes = item.TryGetProperty("maxFileSizeBytes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt64(out var mVal) && mVal > 0
                ? mVal
                : null;

            var bgHex = item.TryGetProperty("backgroundColorHex", out var bg) && bg.ValueKind == JsonValueKind.String
                ? bg.GetString()?.Trim()
                : null;

            var sourceUrl = item.TryGetProperty("sourceUrl", out var su) && su.ValueKind == JsonValueKind.String
                ? su.GetString()?.Trim()
                : groundingSources.FirstOrDefault();

            var summary = item.TryGetProperty("summary", out var sm) && sm.ValueKind == JsonValueKind.String
                ? sm.GetString()?.Trim() ?? string.Empty
                : $"Coletado via IA para {portal.Name}.";

            presets.Add(new AiDiscoveredPreset(
                Name: name,
                Platform: portal.Platform,
                ImageType: imageType,
                TargetDimensions: new DimensionsDto(width, height),
                OutputFormat: format,
                Quality: quality,
                MaxFileSizeBytes: maxBytes,
                BackgroundColorHex: string.IsNullOrWhiteSpace(bgHex) ? null : bgHex,
                SourceUrl: string.IsNullOrWhiteSpace(sourceUrl) ? groundingSources.FirstOrDefault() : sourceUrl,
                Summary: summary));
        }

        return new AiPortalCollectionOutput(true, presets, groundingSources);
    }

    private static string BuildPrompt(EcommercePortalTarget portal)
    {
        var refHint = string.IsNullOrWhiteSpace(portal.ReferenceUrl)
            ? string.Empty
            : $"URL de referência sugerida: {portal.ReferenceUrl}. ";
        var notesHint = string.IsNullOrWhiteSpace(portal.Notes)
            ? string.Empty
            : $"Foco da coleta: {portal.Notes}. ";

        return $$"""
        Pesquise na web TODAS as especificações oficiais de TODOS os tipos de imagem exigidos pelo portal de e-commerce "{{portal.Name}}" para publicação de produtos e vitrine da loja.
        {{refHint}}{{notesHint}}
        IMPORTANTE:
        - NÃO retorne apenas 1 imagem. Cada portal de e-commerce possui múltiplos tipos de imagem (foto principal do produto, galeria/zoom, thumbnail, capa de vídeo, banner desktop da loja, banner mobile, logo da loja e banner de categoria).
        - Retorne entre 4 e 10 objetos distintos no JSON Array, cobrindo TODOS os tipos de imagem aplicáveis ao portal "{{portal.Name}}".
        - Retorne SOMENTE um JSON Array válido (sem texto extra antes ou depois), seguindo o modelo abaixo:
        [
          {
            "name": "{{portal.Name}} — Foto Principal",
            "imageType": "ProductMain",
            "width": 1200,
            "height": 1200,
            "outputFormat": "WebP",
            "quality": 90,
            "maxFileSizeBytes": 2000000,
            "backgroundColorHex": "#FFFFFF",
            "sourceUrl": "https://...",
            "summary": "Foto principal do anúncio com fundo branco"
          },
          {
            "name": "{{portal.Name}} — Galeria Zoom HD",
            "imageType": "ProductGallery",
            "width": 1920,
            "height": 1920,
            "outputFormat": "Jpeg",
            "quality": 90,
            "maxFileSizeBytes": 5000000,
            "backgroundColorHex": null,
            "sourceUrl": "https://...",
            "summary": "Fotos secundárias em alta resolução para zoom"
          },
          {
            "name": "{{portal.Name}} — Thumbnail",
            "imageType": "Thumbnail",
            "width": 500,
            "height": 500,
            "outputFormat": "WebP",
            "quality": 85,
            "maxFileSizeBytes": 1000000,
            "backgroundColorHex": "#FFFFFF",
            "sourceUrl": "https://...",
            "summary": "Miniatura de listagem"
          },
          {
            "name": "{{portal.Name}} — Banner Loja",
            "imageType": "StoreBanner",
            "width": 1600,
            "height": 400,
            "outputFormat": "WebP",
            "quality": 85,
            "maxFileSizeBytes": 2000000,
            "backgroundColorHex": null,
            "sourceUrl": "https://...",
            "summary": "Banner horizontal da loja"
          },
          {
            "name": "{{portal.Name}} — Capa de Vídeo",
            "imageType": "VideoCover",
            "width": 1080,
            "height": 1920,
            "outputFormat": "WebP",
            "quality": 85,
            "maxFileSizeBytes": 2000000,
            "backgroundColorHex": null,
            "sourceUrl": "https://...",
            "summary": "Capa/thumbnail para vídeo de produto"
          }
        ]
        Regras obrigatórias:
        - "imageType" deve ser um de: "ProductMain", "ProductGallery", "Thumbnail", "VideoCover", "StoreBanner", "MobileBanner", "StoreLogo", "CategoryBanner", "Other".
        - "outputFormat" deve ser um de: "Jpeg", "Png", "WebP", "Avif".
        - "width" e "height" devem ser inteiros positivos em pixels.
        - "backgroundColorHex" pode ser null se não houver obrigatoriedade de fundo branco.
        - "maxFileSizeBytes" pode ser null se não houver limite especificado.
        """;
    }

    private static IReadOnlyList<string> ExtractGroundingUrls(JsonElement candidate)
    {
        var urls = new List<string>();
        if (!candidate.TryGetProperty("groundingMetadata", out var gm) ||
            !gm.TryGetProperty("groundingChunks", out var chunks) ||
            chunks.ValueKind != JsonValueKind.Array)
            return urls;

        foreach (var chunk in chunks.EnumerateArray())
        {
            if (chunk.TryGetProperty("web", out var web) &&
                web.TryGetProperty("uri", out var uri))
            {
                var value = uri.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    urls.Add(value);
            }
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ExtractJsonArray(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start)
            return null;

        return text[start..(end + 1)];
    }

    private static ImageFormat ParseImageFormat(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ImageFormat.WebP;

        return value.Trim().ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => ImageFormat.Jpeg,
            "png" => ImageFormat.Png,
            "avif" => ImageFormat.Avif,
            _ => ImageFormat.WebP
        };
    }

    private static PresetImageType ParseImageType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return PresetImageType.ProductMain;

        if (Enum.TryParse<PresetImageType>(value.Trim(), ignoreCase: true, out var parsed))
            return parsed;

        return value.Trim().ToLowerInvariant() switch
        {
            "main" or "product" or "cover" => PresetImageType.ProductMain,
            "gallery" or "secondary" => PresetImageType.ProductGallery,
            "thumb" or "miniature" => PresetImageType.Thumbnail,
            "video" or "videothumbnail" => PresetImageType.VideoCover,
            "banner" or "desktopbanner" => PresetImageType.StoreBanner,
            "mobile" => PresetImageType.MobileBanner,
            "logo" => PresetImageType.StoreLogo,
            "category" => PresetImageType.CategoryBanner,
            _ => PresetImageType.Other
        };
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "...";
}
