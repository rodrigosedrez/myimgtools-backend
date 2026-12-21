using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Aplication.Storage;

namespace AiImageStudioApi.Services;

public sealed record StockMediaItemDto(
    string Id,
    string Provider,
    string Title,
    string Author,
    string ThumbUrl,
    string FullUrl,
    int Width,
    int Height,
    string? SourcePageUrl);

public sealed record StockGallerySearchResponse(
    string Provider,
    bool Configured,
    string Query,
    int Page,
    int PerPage,
    int TotalResults,
    bool FromCache,
    string? Notice,
    IReadOnlyList<StockMediaItemDto> Items,
    string? DetectedLang = null,
    string? NormalizedQuery = null);

public sealed record StockGalleryImportRequest(
    string ImageUrl,
    string? FileName = null,
    bool RemoveBackground = false);

public sealed record StockGalleryImportResponse(
    string StorageKey,
    string DownloadUrl,
    string ContentType,
    string FileName,
    int Width,
    int Height,
    bool BackgroundRemoved);

public interface IStockMediaGalleryService
{
    Task<StockGallerySearchResponse> SearchAsync(
        string? query,
        int page = 1,
        int perPage = 18,
        bool transparentOnly = false,
        string? lang = null,
        CancellationToken cancellationToken = default,
        string? imageType = null);

    Task<StockGalleryImportResponse> ImportAsync(
        StockGalleryImportRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class StockMediaGalleryService : IStockMediaGalleryService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);
    private static readonly string[] AllowedImageHosts =
    [
        "cdn.pixabay.com",
        "pixabay.com"
    ];

    private sealed record CachedSearch(DateTime ExpiresAtUtc, StockGallerySearchResponse Response);
    private sealed record AiQueryFilterResult(string DetectedLang, string CleanQuery, string EnglishQuery);

    private static readonly ConcurrentDictionary<string, CachedSearch> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, AiQueryFilterResult> _aiFilterCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _httpClient;
    private readonly IAiStudioRuntimeConfig _config;
    private readonly IAiImageEnhancerService _enhancer;
    private readonly IObjectStorageService _storage;
    private readonly IStockGalleryHealthMonitor _healthMonitor;

    public StockMediaGalleryService(
        HttpClient httpClient,
        IAiStudioRuntimeConfig config,
        IAiImageEnhancerService enhancer,
        IObjectStorageService storage,
        IStockGalleryHealthMonitor healthMonitor)
    {
        _httpClient = httpClient;
        _config = config;
        _enhancer = enhancer;
        _storage = storage;
        _healthMonitor = healthMonitor;
    }

    public async Task<StockGallerySearchResponse> SearchAsync(
        string? query,
        int page = 1,
        int perPage = 18,
        bool transparentOnly = false,
        string? lang = null,
        CancellationToken cancellationToken = default,
        string? imageType = null)
    {
        var q = (query ?? string.Empty).Trim();
        var safePage = Math.Clamp(page, 1, 50);
        var safePerPage = Math.Clamp(perPage, 6, 40);
        var fallbackLang = NormalizePixabayLang(lang);
        var normalizedType = (imageType ?? "all").Trim().ToLowerInvariant();
        if (normalizedType is not ("all" or "photo" or "illustration" or "vector" or "elements"))
            normalizedType = "all";

        // Filtro com IA: detecta o idioma real digitado e extrai palavras-chave limpas para a API
        var aiFilter = string.IsNullOrWhiteSpace(q)
            ? new AiQueryFilterResult(fallbackLang, "design", "design")
            : await DetectAndNormalizeWithAiAsync(q, fallbackLang, cancellationToken);

        var cacheKey = $"pixabay|{normalizedType}|{aiFilter.DetectedLang}|{aiFilter.CleanQuery.ToLowerInvariant()}|{safePage}|{safePerPage}|{transparentOnly}";
        if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
        {
            return cached.Response with { FromCache = true };
        }

        StockGallerySearchResponse result;
        if (normalizedType == "elements")
        {
            // Modo Elementos: busca simultaneamente Vetores + Ilustrações com fundo transparente na Pixabay
            result = await SearchPixabayElementsAsync(aiFilter.CleanQuery, safePage, safePerPage, aiFilter.DetectedLang, cancellationToken);
            if (result.Configured && result.Items.Count < 4 && !string.IsNullOrWhiteSpace(aiFilter.EnglishQuery))
            {
                var enResult = await SearchPixabayElementsAsync(aiFilter.EnglishQuery, safePage, safePerPage, "en", cancellationToken);
                if (enResult.Items.Count > result.Items.Count)
                    result = enResult;
            }
        }
        else
        {
            result = await SearchPixabayAsync(aiFilter.CleanQuery, safePage, safePerPage, transparentOnly, aiFilter.DetectedLang, cancellationToken, normalizedType);

            // Se o acervo no idioma detectado tiver poucos ou zero resultados, usa a tradução otimizada em inglês gerada pela IA
            if (result.Configured && result.Items.Count < 3 && !string.IsNullOrWhiteSpace(aiFilter.EnglishQuery))
            {
                var enResult = await SearchPixabayAsync(aiFilter.EnglishQuery, safePage, safePerPage, transparentOnly, "en", cancellationToken, normalizedType);
                if (enResult.Items.Count > result.Items.Count)
                {
                    result = enResult;
                }
            }
        }

        result = result with
        {
            Query = q,
            DetectedLang = aiFilter.DetectedLang,
            NormalizedQuery = aiFilter.CleanQuery
        };

        if (result.Configured && result.Items.Count > 0)
        {
            _cache[cacheKey] = new CachedSearch(DateTime.UtcNow.Add(CacheTtl), result);
        }

        return result;
    }

    private async Task<StockGallerySearchResponse> SearchPixabayElementsAsync(
        string query,
        int page,
        int perPage,
        string lang,
        CancellationToken cancellationToken)
    {
        var half = Math.Clamp((perPage + 1) / 2, 6, 24);
        var vecTask = SearchPixabayAsync(query, page, half, transparentOnly: true, lang, cancellationToken, "vector");
        var illTask = SearchPixabayAsync(query, page, half, transparentOnly: true, lang, cancellationToken, "illustration");
        await Task.WhenAll(vecTask, illTask);

        var vecRes = vecTask.Result;
        var illRes = illTask.Result;
        if (!vecRes.Configured && !illRes.Configured)
            return vecRes;

        var merged = new List<StockMediaItemDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in vecRes.Items.Concat(illRes.Items))
        {
            if (seen.Add(item.Id))
                merged.Add(item);
        }

        // Fallback gentil para vetores/ilustrações sem colors=transparent se a busca específica retornar poucos resultados
        if (merged.Count < 4)
        {
            var fbVec = await SearchPixabayAsync(query, page, half, transparentOnly: false, lang, cancellationToken, "vector");
            var fbIll = await SearchPixabayAsync(query, page, half, transparentOnly: false, lang, cancellationToken, "illustration");
            foreach (var item in fbVec.Items.Concat(fbIll.Items))
            {
                if (seen.Add(item.Id))
                    merged.Add(item);
            }
        }

        return new StockGallerySearchResponse(
            Provider: "pixabay",
            Configured: true,
            Query: query,
            Page: page,
            PerPage: perPage,
            TotalResults: Math.Max(vecRes.TotalResults + illRes.TotalResults, merged.Count),
            FromCache: false,
            Notice: merged.Count == 0 ? "Nenhum elemento encontrado para esta busca." : null,
            Items: merged.Take(perPage).ToList());
    }

    private async Task<AiQueryFilterResult> DetectAndNormalizeWithAiAsync(
        string rawQuery,
        string fallbackLang,
        CancellationToken cancellationToken)
    {
        var key = $"{fallbackLang}|{rawQuery.ToLowerInvariant()}";
        if (_aiFilterCache.TryGetValue(key, out var cached))
            return cached;

        AiQueryFilterResult? aiResult = null;

        // 1. Tenta Cloudflare Workers AI (LLM gratuito/barato já conectado) ou OpenAI/Gemini se configuradas
        var systemPrompt =
            "You are a search query language detector for a stock photo API (Pixabay). " +
            "Given a user search text, identify its language code ('pt', 'es', or 'en'), extract 1-4 concise search keywords in that same language (removing filler words like 'quero', 'foto de', 'imagen de'), and provide the equivalent 1-4 English keywords. " +
            "Respond ONLY with valid JSON: {\"detectedLang\":\"pt|es|en\",\"cleanQuery\":\"...\",\"englishQuery\":\"...\"}";

        try
        {
            string? rawJson = null;

            if (_config.OpenAiConfigured)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
                var payload = new
                {
                    model = _config.OpenAiModel,
                    temperature = 0.0,
                    max_tokens = 120,
                    messages = new object[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = rawQuery }
                    }
                };
                req.Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                using var resp = await _httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(body);
                    rawJson = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
                }
            }
            else if (_config.GeminiConfigured)
            {
                var geminiUrl = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key={Uri.EscapeDataString(_config.GeminiApiKey)}";
                var payload = new
                {
                    contents = new[]
                    {
                        new { parts = new[] { new { text = $"{systemPrompt}\n\nUser query: {rawQuery}" } } }
                    }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, geminiUrl)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json")
                };
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                using var resp = await _httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(body);
                    rawJson = doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
                }
            }
            else if (!string.IsNullOrWhiteSpace(_config.CloudflareAiAccountId) && !string.IsNullOrWhiteSpace(_config.CloudflareAiApiToken))
            {
                var cfUrl = $"https://api.cloudflare.com/client/v4/accounts/{Uri.EscapeDataString(_config.CloudflareAiAccountId)}/ai/run/@cf/meta/llama-3.1-8b-instruct";
                var payload = new
                {
                    messages = new object[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = rawQuery }
                    },
                    max_tokens = 120
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, cfUrl);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.CloudflareAiApiToken);
                req.Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                using var resp = await _httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("result", out var resEl) && resEl.TryGetProperty("response", out var txtEl))
                        rawJson = txtEl.GetString();
                }
            }

            if (!string.IsNullOrWhiteSpace(rawJson))
            {
                var start = rawJson.IndexOf('{');
                var end = rawJson.LastIndexOf('}');
                if (start >= 0 && end > start)
                {
                    using var parsed = JsonDocument.Parse(rawJson[start..(end + 1)]);
                    var r = parsed.RootElement;
                    var detLang = r.TryGetProperty("detectedLang", out var lEl) ? NormalizePixabayLang(lEl.GetString()) : fallbackLang;
                    var clean = r.TryGetProperty("cleanQuery", out var cEl) ? (cEl.GetString() ?? rawQuery).Trim() : rawQuery;
                    var enQ = r.TryGetProperty("englishQuery", out var eEl) ? (eEl.GetString() ?? clean).Trim() : clean;
                    if (!string.IsNullOrWhiteSpace(clean))
                        aiResult = new AiQueryFilterResult(detLang, clean, string.IsNullOrWhiteSpace(enQ) ? clean : enQ);
                }
            }
        }
        catch
        {
            // fallback heurístico abaixo
        }

        aiResult ??= DetectLanguageHeuristically(rawQuery, fallbackLang);
        _aiFilterCache[key] = aiResult;
        return aiResult;
    }

    private static AiQueryFilterResult DetectLanguageHeuristically(string rawQuery, string fallbackLang)
    {
        var lower = rawQuery.ToLowerInvariant();
        string lang = fallbackLang;

        if (lower.Contains('ç') || lower.Contains('ã') || lower.Contains('õ') ||
            System.Text.RegularExpressions.Regex.IsMatch(lower, @"\b(de|da|do|das|dos|com|para|sem|pizzaria|promo[çc][ãa]o|lanche|bolo|cachorro|praia|fundo|vermelho|azul|neg[oó]cios)\b"))
        {
            lang = "pt";
        }
        else if (lower.Contains('ñ') || lower.Contains('¿') || lower.Contains('¡') ||
            System.Text.RegularExpressions.Regex.IsMatch(lower, @"\b(el|la|los|las|con|para|sin|perro|playa|comida|descuento|fondo|rojo|negocios)\b"))
        {
            lang = "es";
        }
        else if (System.Text.RegularExpressions.Regex.IsMatch(lower, @"\b(the|with|for|background|food|beach|dog|cat|coffee|neon|studio|business|sale|burger|cake|city)\b"))
        {
            lang = "en";
        }

        // Remove palavras de preenchimento comuns
        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            rawQuery,
            @"\b(quero|uma?|foto|imagem|imagen|picture|photo|of|de|da|do|com|con|para|por favor|please)\b",
            " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = rawQuery;

        return new AiQueryFilterResult(lang, cleaned, cleaned);
    }

    private static string NormalizePixabayLang(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "pt";
        var lower = raw.Trim().ToLowerInvariant();
        if (lower.StartsWith("pt")) return "pt";
        if (lower.StartsWith("es")) return "es";
        if (lower.StartsWith("en")) return "en";
        return "en";
    }

    private async Task<StockGallerySearchResponse> SearchPixabayAsync(
        string query,
        int page,
        int perPage,
        bool transparentOnly,
        string lang,
        CancellationToken cancellationToken,
        string imageType = "all")
    {
        if (!_config.PixabayConfigured)
        {
            return new StockGallerySearchResponse(
                Provider: "pixabay",
                Configured: false,
                Query: query,
                Page: page,
                PerPage: perPage,
                TotalResults: 0,
                FromCache: false,
                Notice: "Erro de conexão com a galeria no momento. Tente novamente em instantes.",
                Items: []);
        }

        var safeQ = string.IsNullOrWhiteSpace(query) ? "design" : query;
        var colorFilter = transparentOnly ? "&colors=transparent" : string.Empty;
        var safeType = imageType is "photo" or "illustration" or "vector" ? imageType : "all";
        var url = $"https://pixabay.com/api/?key={Uri.EscapeDataString(_config.PixabayApiKey)}&q={Uri.EscapeDataString(safeQ)}&lang={lang}&image_type={safeType}&safesearch=true&page={page}&per_page={perPage}{colorFilter}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("MyImgTools/1.0");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _healthMonitor.MarkUnavailable($"HTTP {(int)resp.StatusCode} ao consultar a galeria.");
                return new StockGallerySearchResponse(
                    "pixabay", true, query, page, perPage, 0, false,
                    $"Erro HTTP {(int)resp.StatusCode} ao consultar a galeria.", []);
            }

            _healthMonitor.MarkAvailable();

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var total = root.TryGetProperty("totalHits", out var tr) && tr.ValueKind == JsonValueKind.Number
                ? tr.GetInt32()
                : 0;

            var items = new List<StockMediaItemDto>();
            if (root.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hits.EnumerateArray())
                {
                    var id = h.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N");
                    var tags = h.TryGetProperty("tags", out var tEl) ? tEl.GetString() : null;
                    var user = h.TryGetProperty("user", out var uEl) ? uEl.GetString() ?? "Gallery" : "Gallery";
                    var w = h.TryGetProperty("imageWidth", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? wEl.GetInt32() : 1200;
                    var ht = h.TryGetProperty("imageHeight", out var htEl) && htEl.ValueKind == JsonValueKind.Number ? htEl.GetInt32() : 800;
                    var pageUrl = h.TryGetProperty("pageURL", out var pEl) ? pEl.GetString() : null;
                    var thumb = h.TryGetProperty("webformatURL", out var wfEl) ? wfEl.GetString() ?? string.Empty
                        : h.TryGetProperty("previewURL", out var pvEl) ? pvEl.GetString() ?? string.Empty : string.Empty;
                    var full = h.TryGetProperty("largeImageURL", out var lgEl) ? lgEl.GetString() ?? string.Empty : thumb;

                    if (Uri.TryCreate(thumb, UriKind.Absolute, out var thumbUri) && thumbUri.Scheme == Uri.UriSchemeHttps &&
                        Uri.TryCreate(full, UriKind.Absolute, out var fullUri) && fullUri.Scheme == Uri.UriSchemeHttps)
                    {
                        items.Add(new StockMediaItemDto(
                            Id: $"gallery_{id}",
                            Provider: "pixabay",
                            Title: string.IsNullOrWhiteSpace(tags) ? $"Image {id}" : tags.Trim(),
                            Author: user,
                            ThumbUrl: thumb,
                            FullUrl: full,
                            Width: w,
                            Height: ht,
                            SourcePageUrl: pageUrl));
                    }
                }
            }

            return new StockGallerySearchResponse("pixabay", true, query, page, perPage, total > 0 ? total : items.Count, false, null, items);
        }
        catch (Exception ex)
        {
            _healthMonitor.MarkUnavailable($"Falha de rede: {ex.Message}");
            return new StockGallerySearchResponse("pixabay", true, query, page, perPage, 0, false, "Erro de conexão com a galeria no momento. Tente novamente em instantes.", []);
        }
    }

    public async Task<StockGalleryImportResponse> ImportAsync(
        StockGalleryImportRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ImageUrl) ||
            !Uri.TryCreate(request.ImageUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !AllowedImageHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("URL de imagem inválida ou não autorizada para importação.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd("MyImgTools/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(25));

        using var resp = await _httpClient.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();

        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token);
        if (bytes.Length < 256)
            throw new InvalidOperationException("Imagem retornada pela galeria está vazia ou corrompida.");

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
        var bgRemoved = false;

        if (request.RemoveBackground)
        {
            var cutout = await _enhancer.RemoveBackgroundAsync(
                bytes,
                request.FileName ?? "gallery_item.png",
                backgroundColorHex: null,
                addStudioShadow: false,
                allowDevFallback: true,
                tolerance: 38,
                neuralModel: "birefnet-general-lite",
                ct: cancellationToken);

            if (cutout.Succeeded && cutout.OutputBytes is { Length: > 0 })
            {
                bytes = cutout.OutputBytes;
                contentType = cutout.ContentType;
                bgRemoved = true;
            }
        }

        var (outW, outH) = _enhancer.GetDimensions(bytes);
        var ext = contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png"
            : contentType.Contains("webp", StringComparison.OrdinalIgnoreCase) ? ".webp"
            : ".jpg";

        var baseName = string.IsNullOrWhiteSpace(request.FileName)
            ? $"gallery_{Guid.NewGuid():N}"
            : Path.GetFileNameWithoutExtension(request.FileName);
        var finalFileName = $"{baseName}{ext}";

        var stored = await _storage.SaveAsync("ai/gallery-imports", finalFileName, bytes, contentType, cancellationToken);

        return new StockGalleryImportResponse(
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            ContentType: contentType,
            FileName: finalFileName,
            Width: outW,
            Height: outH,
            BackgroundRemoved: bgRemoved);
    }
}
