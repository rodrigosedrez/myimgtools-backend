using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aplication.Storage;

namespace AiImageStudioApi.Services;

public sealed record FlyerPlanRequest(
    string Prompt,
    int Width = 1080,
    int Height = 1350,
    string Locale = "pt-BR",
    string PlannerProvider = "openai"); // "openai" | "gemini" | "cloudflare" | "local"

public sealed record FlyerBackgroundSpec(
    string Prompt,
    string Category,
    string PrimaryColorHex,
    string SecondaryColorHex,
    string StorageKey,
    string DownloadUrl,
    int Width,
    int Height);

public sealed record FlyerImageLayerSpec(
    string Id,
    string Label,
    string Prompt,
    double XPercent,
    double YPercent,
    double ScalePercent,
    bool RemoveBackgroundRecommended);

public sealed record FlyerTextLayerSpec(
    string Id,
    string Role, // "headline" | "subheadline" | "offer" | "details" | "cta" | "contact"
    string Text,
    string FontFamily,
    int FontSize,
    int FontWeight,
    string ColorHex,
    string BackgroundColorHex,
    string StrokeColorHex,
    double XPercent,
    double YPercent,
    bool Uppercase,
    double LetterSpacing,
    string TextAlign);

public sealed record FlyerShapeLayerSpec(
    string Id,
    string ShapeType, // "ribbon" | "badge" | "card" | "circle"
    string Label,
    string FillColorHex,
    string StrokeColorHex,
    double XPercent,
    double YPercent,
    double ScalePercent,
    double Rotation,
    double Opacity);

public sealed record FlyerPlanResponse(
    string OriginalPrompt,
    string RequestedProvider,
    string PlannerUsed,
    string ImageEngineUsed,
    string Category,
    int CanvasWidth,
    int CanvasHeight,
    FlyerBackgroundSpec Background,
    IReadOnlyList<FlyerShapeLayerSpec> Shapes,
    IReadOnlyList<FlyerImageLayerSpec> Images,
    IReadOnlyList<FlyerTextLayerSpec> Texts,
    long ElapsedMs,
    string Note);

public interface IFlyerLayerPlannerService
{
    Task<FlyerPlanResponse> PlanFlyerAsync(FlyerPlanRequest request, CancellationToken cancellationToken = default);
}

public sealed class FlyerLayerPlannerService : IFlyerLayerPlannerService
{
    private readonly HttpClient _httpClient;
    private readonly IAiStudioRuntimeConfig _config;
    private readonly IObjectStorageService _storage;
    private readonly ICloudflareWorkersAiImageService? _cloudflareAi;
    private readonly IThumbnailLayerPlannerService? _layerGenerator;

    private static readonly HashSet<string> ImageEngineProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "fal-flux-dev",
        "fal-ideogram",
        "fal-flux-pro",
        "fal-recraft",
        "cloudflare-flux",
        "cloudflare-flux-hq"
    };

    public FlyerLayerPlannerService(
        HttpClient httpClient,
        IAiStudioRuntimeConfig config,
        IObjectStorageService storage,
        ICloudflareWorkersAiImageService? cloudflareAi = null,
        IThumbnailLayerPlannerService? layerGenerator = null)
    {
        _httpClient = httpClient;
        _config = config;
        _storage = storage;
        _cloudflareAi = cloudflareAi;
        _layerGenerator = layerGenerator;
    }

    public async Task<FlyerPlanResponse> PlanFlyerAsync(FlyerPlanRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var prompt = (request.Prompt ?? string.Empty).Trim();
        var width = Math.Clamp(request.Width, 512, 2400);
        var height = Math.Clamp(request.Height, 512, 2400);
        var requested = string.IsNullOrWhiteSpace(request.PlannerProvider)
            ? "openai"
            : request.PlannerProvider.Trim().ToLowerInvariant();

        var isImageEngineSelection = ImageEngineProviders.Contains(requested);

        ParsedFlyerBlueprint? blueprint = null;
        string plannerUsed = "Analisador Estruturado Local";

        if (isImageEngineSelection)
        {
            // Quando o usuário escolhe um motor de imagem (fal.ai / Cloudflare FLUX) no teste comparativo,
            // usa o melhor LLM disponível para separar as camadas e gera o fundo no motor de imagem selecionado.
            if (_config.OpenAiConfigured)
            {
                blueprint = await TryPlanWithOpenAiAsync(prompt, width, height, request.Locale, cancellationToken);
                if (blueprint is not null) plannerUsed = $"OpenAI GPT ({_config.OpenAiModel})";
            }
            if (blueprint is null && _config.GeminiConfigured)
            {
                blueprint = await TryPlanWithGeminiAsync(prompt, width, height, request.Locale, cancellationToken);
                if (blueprint is not null) plannerUsed = "Google Gemini 2.5 Flash";
            }
            if (blueprint is null && !string.IsNullOrWhiteSpace(_config.CloudflareAiAccountId) && !string.IsNullOrWhiteSpace(_config.CloudflareAiApiToken))
            {
                blueprint = await TryPlanWithCloudflareLlmAsync(prompt, width, height, request.Locale, cancellationToken);
                if (blueprint is not null) plannerUsed = "Cloudflare Workers AI (Llama 3.1)";
            }
            if (blueprint is null)
            {
                blueprint = DecomposeFlyerLocally(prompt, width, height);
                plannerUsed = "Analisador Estruturado Local";
            }
        }
        else if (requested == "openai" && _config.OpenAiConfigured)
        {
            blueprint = await TryPlanWithOpenAiAsync(prompt, width, height, request.Locale, cancellationToken);
            if (blueprint is not null)
                plannerUsed = $"OpenAI GPT ({_config.OpenAiModel})";
        }
        else if (requested == "gemini" && _config.GeminiConfigured)
        {
            blueprint = await TryPlanWithGeminiAsync(prompt, width, height, request.Locale, cancellationToken);
            if (blueprint is not null)
                plannerUsed = "Google Gemini 2.5 Flash";
        }
        else if (requested == "cloudflare" && !string.IsNullOrWhiteSpace(_config.CloudflareAiAccountId) && !string.IsNullOrWhiteSpace(_config.CloudflareAiApiToken))
        {
            blueprint = await TryPlanWithCloudflareLlmAsync(prompt, width, height, request.Locale, cancellationToken);
            if (blueprint is not null)
                plannerUsed = "Cloudflare Workers AI (Llama 3.1)";
        }

        if (blueprint is null)
        {
            blueprint = DecomposeFlyerLocally(prompt, width, height);
            plannerUsed = requested == "local"
                ? "Analisador Estruturado Local"
                : $"Analisador Estruturado Local (fallback de {requested.ToUpperInvariant()})";
        }

        // Gera o fundo real do flyer: se um motor de imagem específico foi escolhido (fal.ai / Cloudflare HQ),
        // delega ao gerador unificado; caso contrário usa Cloudflare FLUX.1 [schnell] (4 steps).
        string imgEngineUsed = "Motor Local";
        string bgStorageKey;
        string bgDownloadUrl;
        var bgPrompt = $"{blueprint.BackgroundPrompt}, clean commercial flyer background design, no text, no letters, no watermark, ample negative space for typography, studio lighting, ultra crisp";

        if (isImageEngineSelection && _layerGenerator is not null)
        {
            var tier = requested == "cloudflare-flux" ? "draft" : "pro";
            var gen = await _layerGenerator.GenerateLayerImageAsync(
                new GenerateLayerImageRequest(
                    Prompt: bgPrompt,
                    LayerType: "background",
                    Width: width,
                    Height: height,
                    RemoveBackground: false,
                    ImageProvider: requested,
                    QualityTier: tier),
                cancellationToken);
            bgStorageKey = gen.StorageKey;
            bgDownloadUrl = gen.DownloadUrl;
            imgEngineUsed = gen.ProviderUsed;
        }
        else
        {
            byte[] bgBytes;
            string bgExt = ".jpg";
            string bgContentType = "image/jpeg";

            if (_cloudflareAi is { IsConfigured: true })
            {
                var cf = await _cloudflareAi.GenerateImageAsync(bgPrompt, steps: 4, cancellationToken);
                if (cf.Succeeded && cf.ImageBytes is { Length: > 0 })
                {
                    bgBytes = cf.ImageBytes;
                    bgContentType = cf.ContentType;
                    bgExt = bgContentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
                    imgEngineUsed = cf.ProviderLabel;
                }
                else
                {
                    bgBytes = ThumbnailLayerPlannerService.RenderProceduralBackground(width, height, blueprint.Mood, blueprint.PrimaryColorHex, blueprint.SecondaryColorHex);
                    bgExt = ".png";
                    bgContentType = "image/png";
                }
            }
            else
            {
                bgBytes = ThumbnailLayerPlannerService.RenderProceduralBackground(width, height, blueprint.Mood, blueprint.PrimaryColorHex, blueprint.SecondaryColorHex);
                bgExt = ".png";
                bgContentType = "image/png";
            }

            var storedBg = await _storage.SaveAsync(
                "ai/flyer-backgrounds",
                $"flyer_bg_{width}x{height}{bgExt}",
                bgBytes,
                bgContentType,
                cancellationToken);
            bgStorageKey = storedBg.StorageKey;
            bgDownloadUrl = $"/api/v1/files/{storedBg.StorageKey}";
        }

        sw.Stop();

        return new FlyerPlanResponse(
            OriginalPrompt: prompt,
            RequestedProvider: requested,
            PlannerUsed: plannerUsed,
            ImageEngineUsed: imgEngineUsed,
            Category: blueprint.Category,
            CanvasWidth: width,
            CanvasHeight: height,
            Background: new FlyerBackgroundSpec(
                Prompt: blueprint.BackgroundPrompt,
                Category: blueprint.Category,
                PrimaryColorHex: blueprint.PrimaryColorHex,
                SecondaryColorHex: blueprint.SecondaryColorHex,
                StorageKey: bgStorageKey,
                DownloadUrl: bgDownloadUrl,
                Width: width,
                Height: height),
            Shapes: blueprint.Shapes,
            Images: blueprint.Images,
            Texts: blueprint.Texts,
            ElapsedMs: sw.ElapsedMilliseconds,
            Note: $"Flyer separado em {blueprint.Images.Count} camada(s) de imagem, {blueprint.Texts.Count} texto(s) e {blueprint.Shapes.Count} forma(s). Cada elemento pode ser gerado ou editado individualmente.");
    }

    private const string SystemPlannerInstruction = """
        You are an expert graphic designer and layout decomposer for commercial flyers.
        Given a user's prompt, decompose the flyer into INDEPENDENT editable layers in strict JSON:
        {
          "category": "promocional|evento|gastronomia|moda|servicos|fitness|tecnologia",
          "mood": "explosion|neon|studio|luxury|food|fresh",
          "backgroundPrompt": "rich visual description for the background ONLY, strictly NO text or letters",
          "primaryColorHex": "#4F46E5",
          "secondaryColorHex": "#06B6D4",
          "shapes": [
            { "shapeType": "ribbon|badge|card|circle", "label": "Selo Oferta", "fillColorHex": "#DC2626", "strokeColorHex": "#FFFFFF", "xPercent": 80, "yPercent": 24, "scalePercent": 28, "rotation": -8, "opacity": 95 }
          ],
          "images": [
            { "label": "Elemento 1", "prompt": "detailed isolated subject prompt for image generation", "xPercent": 50, "yPercent": 50, "scalePercent": 62, "removeBackgroundRecommended": true }
          ],
          "texts": [
            { "role": "headline|subheadline|offer|details|cta|contact", "text": "SHORT PUNCHY TEXT", "fontFamily": "Bebas Neue|Montserrat|Oswald|Playfair Display|Poppins|Anton|Plus Jakarta Sans", "fontSize": 68, "fontWeight": 800, "colorHex": "#FFFFFF", "backgroundColorHex": "transparent|#4F46E5|#DC2626", "strokeColorHex": "#0B0F19", "xPercent": 50, "yPercent": 14, "uppercase": true, "letterSpacing": 1, "textAlign": "center" }
          ]
        }
        Rules:
        - Output ONLY valid JSON.
        - Separate each distinct visual item/product/person mentioned by the user into its own entry in "images" (up to 6).
        - Separate headline, subtitle, discount/price, date/details, call-to-action and contact into distinct entries in "texts" (up to 6).
        - Preserve the user's language in all text layers.
        """;

    private async Task<ParsedFlyerBlueprint?> TryPlanWithOpenAiAsync(string prompt, int w, int h, string locale, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
            var payload = new
            {
                model = _config.OpenAiModel,
                response_format = new { type = "json_object" },
                temperature = 0.7,
                messages = new object[]
                {
                    new { role = "system", content = SystemPlannerInstruction },
                    new { role = "user", content = $"Canvas: {w}x{h}. Locale: {locale}. Prompt: {prompt}" }
                }
            };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return string.IsNullOrWhiteSpace(content) ? null : ParseBlueprintJson(content, prompt);
        }
        catch
        {
            return null;
        }
    }

    private async Task<ParsedFlyerBlueprint?> TryPlanWithGeminiAsync(string prompt, int w, int h, string locale, CancellationToken ct)
    {
        try
        {
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key={Uri.EscapeDataString(_config.GeminiApiKey)}";
            var payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new[]
                        {
                            new { text = $"{SystemPlannerInstruction}\n\nCanvas: {w}x{h}. Locale: {locale}. Prompt: {prompt}" }
                        }
                    }
                },
                generationConfig = new { responseMimeType = "application/json" }
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
            return string.IsNullOrWhiteSpace(text) ? null : ParseBlueprintJson(text, prompt);
        }
        catch
        {
            return null;
        }
    }

    private async Task<ParsedFlyerBlueprint?> TryPlanWithCloudflareLlmAsync(string prompt, int w, int h, string locale, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.cloudflare.com/client/v4/accounts/{Uri.EscapeDataString(_config.CloudflareAiAccountId)}/ai/run/@cf/meta/llama-3.1-8b-instruct";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.CloudflareAiApiToken);
            var payload = new
            {
                messages = new object[]
                {
                    new { role = "system", content = SystemPlannerInstruction },
                    new { role = "user", content = $"Canvas: {w}x{h}. Locale: {locale}. Prompt: {prompt}" }
                }
            };
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));
            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement.GetProperty("result").GetProperty("response").GetString();
            if (string.IsNullOrWhiteSpace(text)) return null;

            var firstBrace = text.IndexOf('{');
            var lastBrace = text.LastIndexOf('}');
            if (firstBrace < 0 || lastBrace <= firstBrace) return null;
            return ParseBlueprintJson(text[firstBrace..(lastBrace + 1)], prompt);
        }
        catch
        {
            return null;
        }
    }

    private static ParsedFlyerBlueprint? ParseBlueprintJson(string json, string fallbackPrompt)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var category = root.TryGetProperty("category", out var cEl) ? cEl.GetString() ?? "promocional" : "promocional";
            var mood = root.TryGetProperty("mood", out var mEl) ? mEl.GetString() ?? "studio" : "studio";
            var bgPrompt = root.TryGetProperty("backgroundPrompt", out var bEl) ? bEl.GetString() ?? fallbackPrompt : fallbackPrompt;
            var primary = root.TryGetProperty("primaryColorHex", out var pEl) ? pEl.GetString() ?? "#4F46E5" : "#4F46E5";
            var secondary = root.TryGetProperty("secondaryColorHex", out var sEl) ? sEl.GetString() ?? "#06B6D4" : "#06B6D4";

            var shapes = new List<FlyerShapeLayerSpec>();
            if (root.TryGetProperty("shapes", out var shArr) && shArr.ValueKind == JsonValueKind.Array)
            {
                var idx = 1;
                foreach (var sh in shArr.EnumerateArray().Take(4))
                {
                    shapes.Add(new FlyerShapeLayerSpec(
                        Id: $"shape_{idx++}",
                        ShapeType: sh.TryGetProperty("shapeType", out var st) ? st.GetString() ?? "badge" : "badge",
                        Label: sh.TryGetProperty("label", out var lb) ? lb.GetString() ?? "Forma" : "Forma",
                        FillColorHex: sh.TryGetProperty("fillColorHex", out var fc) ? fc.GetString() ?? primary : primary,
                        StrokeColorHex: sh.TryGetProperty("strokeColorHex", out var sc) ? sc.GetString() ?? "#FFFFFF" : "#FFFFFF",
                        XPercent: sh.TryGetProperty("xPercent", out var x) ? x.GetDouble() : 78,
                        YPercent: sh.TryGetProperty("yPercent", out var y) ? y.GetDouble() : 25,
                        ScalePercent: sh.TryGetProperty("scalePercent", out var sp) ? sp.GetDouble() : 26,
                        Rotation: sh.TryGetProperty("rotation", out var rt) ? rt.GetDouble() : 0,
                        Opacity: sh.TryGetProperty("opacity", out var op) ? op.GetDouble() : 92));
                }
            }

            var images = new List<FlyerImageLayerSpec>();
            if (root.TryGetProperty("images", out var imArr) && imArr.ValueKind == JsonValueKind.Array)
            {
                var idx = 1;
                foreach (var im in imArr.EnumerateArray().Take(6))
                {
                    images.Add(new FlyerImageLayerSpec(
                        Id: $"fimg_{idx++}",
                        Label: im.TryGetProperty("label", out var lb) ? lb.GetString() ?? $"Elemento {idx}" : $"Elemento {idx}",
                        Prompt: im.TryGetProperty("prompt", out var pr) ? pr.GetString() ?? fallbackPrompt : fallbackPrompt,
                        XPercent: im.TryGetProperty("xPercent", out var x) ? x.GetDouble() : 50,
                        YPercent: im.TryGetProperty("yPercent", out var y) ? y.GetDouble() : 52,
                        ScalePercent: im.TryGetProperty("scalePercent", out var sp) ? sp.GetDouble() : 58,
                        RemoveBackgroundRecommended: !im.TryGetProperty("removeBackgroundRecommended", out var rb) || rb.GetBoolean()));
                }
            }

            var texts = new List<FlyerTextLayerSpec>();
            if (root.TryGetProperty("texts", out var txArr) && txArr.ValueKind == JsonValueKind.Array)
            {
                var idx = 1;
                foreach (var tx in txArr.EnumerateArray().Take(6))
                {
                    texts.Add(new FlyerTextLayerSpec(
                        Id: $"ftxt_{idx++}",
                        Role: tx.TryGetProperty("role", out var rl) ? rl.GetString() ?? "headline" : "headline",
                        Text: tx.TryGetProperty("text", out var t) ? t.GetString() ?? "OFERTA" : "OFERTA",
                        FontFamily: tx.TryGetProperty("fontFamily", out var ff) ? ff.GetString() ?? "Montserrat" : "Montserrat",
                        FontSize: tx.TryGetProperty("fontSize", out var fs) ? fs.GetInt32() : 54,
                        FontWeight: tx.TryGetProperty("fontWeight", out var fw) ? fw.GetInt32() : 800,
                        ColorHex: tx.TryGetProperty("colorHex", out var ch) ? ch.GetString() ?? "#FFFFFF" : "#FFFFFF",
                        BackgroundColorHex: tx.TryGetProperty("backgroundColorHex", out var bg) ? bg.GetString() ?? "transparent" : "transparent",
                        StrokeColorHex: tx.TryGetProperty("strokeColorHex", out var st) ? st.GetString() ?? "#0B0F19" : "#0B0F19",
                        XPercent: tx.TryGetProperty("xPercent", out var x) ? x.GetDouble() : 50,
                        YPercent: tx.TryGetProperty("yPercent", out var y) ? y.GetDouble() : 16,
                        Uppercase: tx.TryGetProperty("uppercase", out var up) && up.GetBoolean(),
                        LetterSpacing: tx.TryGetProperty("letterSpacing", out var ls) ? ls.GetDouble() : 0,
                        TextAlign: tx.TryGetProperty("textAlign", out var ta) ? ta.GetString() ?? "center" : "center"));
                }
            }

            return new ParsedFlyerBlueprint(category, mood, bgPrompt, primary, secondary, shapes, images, texts);
        }
        catch
        {
            return null;
        }
    }

    public static ParsedFlyerBlueprint DecomposeFlyerLocally(string prompt, int width, int height)
    {
        var lower = prompt.ToLowerInvariant();
        var (category, mood, primary, secondary) = lower switch
        {
            var s when Regex.IsMatch(s, "pizza|hambur|burger|lanche|restaurante|café|doces|açaí|sushi|churrasco|comida")
                => ("gastronomia", "explosion", "#EA580C", "#FACC15"),
            var s when Regex.IsMatch(s, "festa|show|balada|dj|evento|festival|música|neon|noite")
                => ("evento", "neon", "#7C3AED", "#EC4899"),
            var s when Regex.IsMatch(s, "academia|fitness|treino|esporte|corrida|suplemento")
                => ("fitness", "studio", "#10B981", "#06B6D4"),
            var s when Regex.IsMatch(s, "moda|roupa|beleza|estética|salão|perfume|joia|luxo")
                => ("moda", "studio", "#DB2777", "#F59E0B"),
            _ => ("promocional", "studio", "#4F46E5", "#06B6D4")
        };

        // Extrai oferta/preço/desconto se mencionado
        var offerMatch = Regex.Match(prompt, @"(\d+\s*%\s*off|\d+\s*%\s*de\s*desconto|r\$\s*\d+[\.,]?\d*|\$\s*\d+[\.,]?\d*|2\s*por\s*1|frete\s*gr[aá]tis)", RegexOptions.IgnoreCase);
        var contactMatch = Regex.Match(prompt, @"(@[\w\.]+|\(\d{2}\)\s*\d{4,5}-?\d{4}|www\.[\w\.-]+)", RegexOptions.IgnoreCase);

        // Extrai título principal limpo
        var headline = "GRANDE OFERTA";
        var quoteMatch = Regex.Match(prompt, "[\"“”']([^\"“”']{3,50})[\"“”']");
        if (quoteMatch.Success)
        {
            headline = quoteMatch.Groups[1].Value.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(prompt))
        {
            var words = prompt.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length > 2 && !Regex.IsMatch(w, "^(quero|criar|fazer|um|uma|flyer|panfleto|cartaz|para|com|sobre|que|tenha)$", RegexOptions.IgnoreCase))
                .Take(4)
                .ToArray();
            if (words.Length > 0)
                headline = string.Join(' ', words).ToUpperInvariant();
        }

        var texts = new List<FlyerTextLayerSpec>
        {
            new("ftxt_1", "headline", headline, "Bebas Neue", 74, 900, "#FFFFFF", "transparent", "#0B0F19", 50, 14, true, 2, "center"),
            new("ftxt_2", "subheadline", "CONDIÇÃO ESPECIAL POR TEMPO LIMITADO", "Montserrat", 28, 700, "#F8FAFC", primary, "transparent", 50, 24, true, 1, "center")
        };

        if (offerMatch.Success)
        {
            texts.Add(new("ftxt_3", "offer", offerMatch.Value.ToUpperInvariant(), "Anton", 56, 900, "#FFFFFF", "#DC2626", "#0B0F19", 78, 36, true, 1, "center"));
        }
        else
        {
            texts.Add(new("ftxt_3", "offer", "ATÉ 40% OFF", "Anton", 52, 900, "#FFFFFF", "#DC2626", "#0B0F19", 78, 36, true, 1, "center"));
        }

        texts.Add(new("ftxt_4", "cta", "GARANTA O SEU HOJE", "Poppins", 30, 800, "#0B0F19", "#FACC15", "transparent", 50, 84, true, 1, "center"));
        texts.Add(new("ftxt_5", "contact", contactMatch.Success ? contactMatch.Value : "@suamarca · (00) 90000-0000", "Plus Jakarta Sans", 22, 600, "#E2E8F0", "rgba(11,15,25,0.65)", "transparent", 50, 93, false, 0.5, "center"));

        // Separa elementos visuais sugeridos em camadas independentes
        var images = new List<FlyerImageLayerSpec>
        {
            new("fimg_1", "Destaque Principal", $"{prompt}, commercial hero product or subject, isolated studio shot", 46, 54, 62, true)
        };

        var shapes = new List<FlyerShapeLayerSpec>
        {
            new("shape_1", "badge", "Selo Destaque", "#DC2626", "#FFFFFF", 78, 36, 26, -8, 92),
            new("shape_2", "ribbon", "Faixa Rodapé", primary, "transparent", 50, 92, 95, 0, 80)
        };

        return new ParsedFlyerBlueprint(
            Category: category,
            Mood: mood,
            BackgroundPrompt: $"Commercial {category} flyer background inspired by: {prompt}",
            PrimaryColorHex: primary,
            SecondaryColorHex: secondary,
            Shapes: shapes,
            Images: images,
            Texts: texts);
    }

    public sealed record ParsedFlyerBlueprint(
        string Category,
        string Mood,
        string BackgroundPrompt,
        string PrimaryColorHex,
        string SecondaryColorHex,
        IReadOnlyList<FlyerShapeLayerSpec> Shapes,
        IReadOnlyList<FlyerImageLayerSpec> Images,
        IReadOnlyList<FlyerTextLayerSpec> Texts);
}
