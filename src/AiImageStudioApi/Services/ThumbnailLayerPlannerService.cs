using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aplication.Storage;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AiImageStudioApi.Services;

public sealed record ThumbnailPlanRequest(
    string Prompt,
    int Width = 1280,
    int Height = 720,
    string? Locale = "pt-BR");

public sealed record PlannedBackgroundLayer(
    string Prompt,
    string ThemeMood,
    string PrimaryColorHex,
    string SecondaryColorHex,
    string StorageKey,
    string DownloadUrl,
    int Width,
    int Height);

public sealed record PlannedSubjectSlot(
    string Id,
    string Label,
    string Prompt,
    double SuggestedXPercent,
    double SuggestedYPercent,
    double SuggestedScalePercent,
    bool RemoveBackgroundRecommended);

public sealed record PlannedTextLayer(
    string Id,
    string Text,
    string ReelsStylePreset,
    string TextColorHex,
    string BackgroundColorHex,
    string StrokeColorHex,
    int FontSize,
    double XPercent,
    double YPercent,
    bool Uppercase);

public sealed record ThumbnailLayerPlanResponse(
    string OriginalPrompt,
    string EngineUsed,
    int CanvasWidth,
    int CanvasHeight,
    PlannedBackgroundLayer Background,
    IReadOnlyList<PlannedSubjectSlot> Subjects,
    IReadOnlyList<PlannedTextLayer> Texts,
    long ElapsedMs,
    string Note);

public sealed record GenerateLayerImageRequest(
    string Prompt,
    string LayerType = "background",
    int Width = 1280,
    int Height = 720,
    bool RemoveBackground = false,
    string? ImageProvider = null,
    string? QualityTier = null);

public sealed record GenerateLayerImageResponse(
    string Prompt,
    string LayerType,
    string ProviderUsed,
    bool BackgroundRemoved,
    string StorageKey,
    string DownloadUrl,
    string ContentType,
    int Width,
    int Height,
    long SizeBytes,
    long ElapsedMs);

public interface IThumbnailLayerPlannerService
{
    Task<ThumbnailLayerPlanResponse> PlanAndGenerateLayersAsync(
        ThumbnailPlanRequest request,
        CancellationToken cancellationToken = default);

    Task<GenerateLayerImageResponse> GenerateLayerImageAsync(
        GenerateLayerImageRequest request,
        CancellationToken cancellationToken = default);
}

public sealed partial class ThumbnailLayerPlannerService : IThumbnailLayerPlannerService
{
    private readonly IObjectStorageService _storage;
    private readonly IAiStudioRuntimeConfig _runtimeConfig;
    private readonly IAiImageEnhancerService _enhancer;
    private readonly ICloudflareWorkersAiImageService _cloudflareAi;
    private readonly HttpClient _httpClient;

    public ThumbnailLayerPlannerService(
        IObjectStorageService storage,
        IAiStudioRuntimeConfig runtimeConfig,
        IAiImageEnhancerService enhancer,
        ICloudflareWorkersAiImageService cloudflareAi,
        HttpClient httpClient)
    {
        _storage = storage;
        _runtimeConfig = runtimeConfig;
        _enhancer = enhancer;
        _cloudflareAi = cloudflareAi;
        _httpClient = httpClient;
    }

    public async Task<ThumbnailLayerPlanResponse> PlanAndGenerateLayersAsync(
        ThumbnailPlanRequest request,
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var prompt = (request.Prompt ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Informe uma descrição para a IA gerar as camadas da thumbnail.", nameof(request));

        var width = Math.Clamp(request.Width <= 0 ? 1280 : request.Width, 320, 2560);
        var height = Math.Clamp(request.Height <= 0 ? 720 : request.Height, 320, 2560);

        // 1. Fatora o prompt em camadas estruturadas (Fundo, Personagens/Elementos e Textos)
        var factored = DecomposePromptLocally(prompt);
        var engineUsed = "Decompositor IA Local + Renderizador Procedural ($0)";

        // Se Gemini estiver configurado, enriquece a decomposição (mantendo fallback resiliente)
        if (_runtimeConfig.GeminiConfigured)
        {
            var aiFactored = await TryDecomposeWithGeminiAsync(prompt, cancellationToken);
            if (aiFactored is not null)
            {
                factored = aiFactored;
                engineUsed = $"Gemini ({_runtimeConfig.GeminiImageModel}) + Camadas Editáveis";
            }
        }

        // 2. Gera imagem real de fundo (Cloudflare Workers AI FLUX.1 [schnell] primeiro -> fallback procedural)
        byte[] bgBytes;
        string bgContentType = "image/webp";
        string bgExt = ".webp";

        if (_cloudflareAi.IsConfigured)
        {
            var cfBg = await _cloudflareAi.GenerateImageAsync(
                $"{factored.BackgroundPrompt}, cinematic YouTube thumbnail background scene, dramatic lighting, ultra detailed, no text, no watermark",
                steps: 4,
                cancellationToken);
            if (cfBg.Succeeded && cfBg.ImageBytes is { Length: > 0 })
            {
                bgBytes = cfBg.ImageBytes;
                bgContentType = cfBg.ContentType;
                bgExt = bgContentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
                engineUsed = $"{cfBg.ProviderLabel} + Camadas Editáveis";
            }
            else
            {
                bgBytes = RenderProceduralBackground(width, height, factored.ThemeMood, factored.PrimaryColor, factored.SecondaryColor);
            }
        }
        else
        {
            bgBytes = RenderProceduralBackground(width, height, factored.ThemeMood, factored.PrimaryColor, factored.SecondaryColor);
        }

        var fileName = $"thumb_bg_{factored.ThemeMood}_{width}x{height}{bgExt}";
        var stored = await _storage.SaveAsync("ai/thumb-layers", fileName, bgBytes, bgContentType, cancellationToken);

        sw.Stop();

        var bgLayer = new PlannedBackgroundLayer(
            Prompt: factored.BackgroundPrompt,
            ThemeMood: factored.ThemeMood,
            PrimaryColorHex: factored.PrimaryColor,
            SecondaryColorHex: factored.SecondaryColor,
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            Width: width,
            Height: height);

        return new ThumbnailLayerPlanResponse(
            OriginalPrompt: prompt,
            EngineUsed: engineUsed,
            CanvasWidth: width,
            CanvasHeight: height,
            Background: bgLayer,
            Subjects: factored.Subjects,
            Texts: factored.Texts,
            ElapsedMs: sw.ElapsedMilliseconds,
            Note: "Prompt fatorado em camadas independentes (Fundo, Personagens e Texto). Arraste, reordene camadas, remova fundos com BiRefNet Lite ou edite os textos no estilo Reels.");
    }

    public async Task<GenerateLayerImageResponse> GenerateLayerImageAsync(
        GenerateLayerImageRequest request,
        CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var prompt = (request.Prompt ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Informe o que deseja gerar/pesquisar para esta camada.", nameof(request));

        var isSubject = string.Equals(request.LayerType, "subject", StringComparison.OrdinalIgnoreCase);
        var width = Math.Clamp(request.Width <= 0 ? (isSubject ? 768 : 1280) : request.Width, 256, 2048);
        var height = Math.Clamp(request.Height <= 0 ? (isSubject ? 768 : 720) : request.Height, 256, 2048);

        var enrichedPrompt = isSubject
            ? $"{prompt}, isolated centered subject on clean solid white background, studio photography, sharp focus, high detail"
            : $"{prompt}, cinematic YouTube thumbnail background scene, dramatic lighting, ultra detailed, no text, no watermark";

        byte[]? imageBytes = null;
        string contentType = "image/webp";
        string providerUsed = "Renderizador Procedural Local ($0)";
        var requestedProvider = (request.ImageProvider ?? "auto").Trim().ToLowerInvariant();
        var qualityTier = (request.QualityTier ?? "draft").Trim().ToLowerInvariant();

        // Roteamento inteligente de 2 camadas (estratégia de margem):
        // - draft (Free / tentativas de teste): Cloudflare FLUX.1 [schnell] (~$0.003/img)
        // - pro (Paid / arte final): fal.ai (FLUX.1 [dev], FLUX 1.1 Pro, Ideogram 2a Turbo, Recraft V3) com fallback automático para FLUX HQ 8 steps
        if (requestedProvider == "auto" && qualityTier == "pro" && _runtimeConfig.FalAiConfigured)
        {
            requestedProvider = isSubject ? "fal-flux-dev" : "fal-ideogram";
        }

        // 0A. Motores Alta Qualidade via fal.ai (uma única FAL_API_KEY acessa FLUX dev/Pro, Ideogram 2a Turbo e Recraft V3)
        if (requestedProvider.StartsWith("fal-", StringComparison.OrdinalIgnoreCase) && _runtimeConfig.FalAiConfigured)
        {
            var falResult = await TryGenerateWithFalAiAsync(requestedProvider, enrichedPrompt, width, height, cancellationToken);
            if (falResult is not null)
            {
                imageBytes = falResult.Value.Bytes;
                contentType = falResult.Value.ContentType;
                providerUsed = falResult.Value.ProviderLabel;
            }
        }

        // 0B. OpenAI Image (quando selecionado explicitamente e OPENAI_API_KEY configurada)
        if (imageBytes is null && requestedProvider == "openai" && !string.IsNullOrWhiteSpace(_runtimeConfig.OpenAiApiKey))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/images/generations");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _runtimeConfig.OpenAiApiKey);
                var payload = new
                {
                    model = "dall-e-3",
                    prompt = enrichedPrompt,
                    n = 1,
                    size = "1024x1024",
                    response_format = "b64_json"
                };
                req.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(45));
                using var resp = await _httpClient.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var rawJson = await resp.Content.ReadAsStringAsync(cts.Token);
                    using var doc = System.Text.Json.JsonDocument.Parse(rawJson);
                    var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString();
                    if (!string.IsNullOrWhiteSpace(b64))
                    {
                        imageBytes = Convert.FromBase64String(b64);
                        contentType = "image/png";
                        providerUsed = "OpenAI DALL-E 3 (Alta Qualidade)";
                    }
                }
            }
            catch
            {
                // segue para fallback abaixo
            }
        }

        // 1. Cloudflare Workers AI (Rascunho econômico 4 steps ou fallback HQ 8 steps quando Pro sem FAL_API_KEY)
        if (imageBytes is null && requestedProvider != "pollinations" && _cloudflareAi.IsConfigured)
        {
            var effectiveCfMode = requestedProvider;
            if (effectiveCfMode.StartsWith("fal-", StringComparison.OrdinalIgnoreCase) || (effectiveCfMode == "auto" && qualityTier == "pro"))
                effectiveCfMode = "cloudflare-flux-hq";

            var (cfModelOverride, cfSteps, cfLabelSuffix) = effectiveCfMode switch
            {
                "cloudflare-flux-hq" => ((string?)null, 8, " [HQ 8 steps]"),
                "cloudflare-sdxl" => ("@cf/stabilityai/stable-diffusion-xl-base-1.0", 8, " [SDXL Base]"),
                "cloudflare-sdxl-lightning" => ("@cf/bytedance/stable-diffusion-xl-lightning", 4, " [SDXL Lightning]"),
                _ => ((string?)null, 4, " [Rascunho 4 steps]")
            };

            var cfRes = await _cloudflareAi.GenerateImageAsync(enrichedPrompt, steps: cfSteps, cancellationToken, cfModelOverride);
            if (cfRes.Succeeded && cfRes.ImageBytes is { Length: > 2048 })
            {
                imageBytes = cfRes.ImageBytes;
                contentType = cfRes.ContentType;
                providerUsed = $"{cfRes.ProviderLabel}{cfLabelSuffix}";
            }
        }

        // 2. Pollinations.ai (selecionado diretamente ou fallback gratuito)
        if (imageBytes is null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(22));
                var seed = Random.Shared.Next(1000, 999999);
                var url = $"https://image.pollinations.ai/prompt/{Uri.EscapeDataString(enrichedPrompt)}?width={width}&height={height}&nologo=true&seed={seed}";
                using var reqMsg = new HttpRequestMessage(HttpMethod.Get, url);
                reqMsg.Headers.UserAgent.ParseAdd("MyImgTools/1.0");
                using var resp = await _httpClient.SendAsync(reqMsg, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var candidate = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                    if (candidate.Length > 2048)
                    {
                        imageBytes = candidate;
                        contentType = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                        providerUsed = requestedProvider == "pollinations"
                            ? "Pollinations AI Image Engine (Selecionado)"
                            : "Pollinations AI Image Engine (Fallback Gratuito)";
                    }
                }
            }
            catch
            {
                // Fallback local resiliente se rede externa estiver bloqueada ou timeout
            }
        }

        if (imageBytes is null)
        {
            var factored = DecomposePromptLocally(prompt);
            imageBytes = RenderProceduralBackground(width, height, factored.ThemeMood, factored.PrimaryColor, factored.SecondaryColor);
            contentType = "image/webp";
            providerUsed = "Renderizador Atmosférico Local ($0 — fallback offline)";
        }

        // 2. Se for camada de personagem/objeto com remoção de fundo ativada, recorta com BiRefNet Lite ONNX!
        var bgRemoved = false;
        if (isSubject && request.RemoveBackground)
        {
            var cutout = await _enhancer.RemoveBackgroundAsync(
                imageBytes,
                "ai_subject.png",
                backgroundColorHex: null,
                addStudioShadow: false,
                allowDevFallback: true,
                tolerance: 38,
                neuralModel: "birefnet-general-lite",
                ct: cancellationToken);

            if (cutout.Succeeded && cutout.OutputBytes is { Length: > 0 })
            {
                imageBytes = cutout.OutputBytes;
                contentType = cutout.ContentType;
                bgRemoved = true;
                providerUsed = $"{providerUsed} + {cutout.ProviderUsed}";
            }
        }

        var (outW, outH) = _enhancer.GetDimensions(imageBytes);
        var ext = contentType.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png"
            : contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || contentType.Contains("jpg", StringComparison.OrdinalIgnoreCase) ? ".jpg"
            : ".webp";

        var fileName = $"ai_{(isSubject ? "subject" : "bg")}_{outW}x{outH}{ext}";
        var stored = await _storage.SaveAsync("ai/generated-layers", fileName, imageBytes, contentType, cancellationToken);

        sw.Stop();

        return new GenerateLayerImageResponse(
            Prompt: prompt,
            LayerType: isSubject ? "subject" : "background",
            ProviderUsed: providerUsed,
            BackgroundRemoved: bgRemoved,
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            ContentType: contentType,
            Width: outW,
            Height: outH,
            SizeBytes: imageBytes.Length,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    private async Task<(byte[] Bytes, string ContentType, string ProviderLabel)?> TryGenerateWithFalAiAsync(
        string providerKey,
        string prompt,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var (endpoint, label, payload) = providerKey switch
        {
            "fal-flux-pro" => (
                "https://fal.run/fal-ai/flux-pro/v1.1",
                "FLUX 1.1 Pro (Alta Qualidade)",
                (object)new { prompt, image_size = new { width = Math.Clamp(width, 512, 1440), height = Math.Clamp(height, 512, 1440) }, output_format = "jpeg" }),
            "fal-ideogram" => (
                "https://fal.run/fal-ai/ideogram/v2a/turbo",
                "Ideogram 2a Turbo (Design & Flyers)",
                (object)new { prompt, aspect_ratio = ResolveAspectRatioLabel(width, height) }),
            "fal-recraft" => (
                "https://fal.run/fal-ai/recraft-v3",
                "Recraft V3 (Design Comercial)",
                (object)new { prompt, image_size = new { width = Math.Clamp(width, 512, 1024), height = Math.Clamp(height, 512, 1024) } }),
            _ => (
                "https://fal.run/fal-ai/flux/dev",
                "FLUX.1 [dev] (Alta Qualidade)",
                (object)new { prompt, image_size = new { width = Math.Clamp(width, 512, 1440), height = Math.Clamp(height, 512, 1440) }, num_inference_steps = 28 })
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_runtimeConfig.FalAiApiKey}");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(45));

            using var resp = await _httpClient.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? imageUrl = null;
            if (root.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array && imagesEl.GetArrayLength() > 0)
            {
                var first = imagesEl[0];
                if (first.TryGetProperty("url", out var urlEl))
                    imageUrl = urlEl.GetString();
            }
            else if (root.TryGetProperty("image", out var singleEl) && singleEl.TryGetProperty("url", out var singleUrlEl))
            {
                imageUrl = singleUrlEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(imageUrl))
                return null;

            using var imgResp = await _httpClient.GetAsync(imageUrl, cts.Token);
            if (!imgResp.IsSuccessStatusCode)
                return null;

            var bytes = await imgResp.Content.ReadAsByteArrayAsync(cts.Token);
            if (bytes.Length < 2048)
                return null;

            var ct = imgResp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
            return (bytes, ct, label);
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveAspectRatioLabel(int width, int height)
    {
        if (width <= 0 || height <= 0) return "1:1";
        var ratio = (double)width / height;
        if (ratio > 1.5) return "16:9";
        if (ratio > 1.15) return "4:3";
        if (ratio < 0.65) return "9:16";
        if (ratio < 0.88) return "4:5";
        return "1:1";
    }

    public sealed record FactoredPromptResult(
        string BackgroundPrompt,
        string ThemeMood,
        string PrimaryColor,
        string SecondaryColor,
        IReadOnlyList<PlannedSubjectSlot> Subjects,
        IReadOnlyList<PlannedTextLayer> Texts);

    public static FactoredPromptResult DecomposePromptLocally(string prompt)
    {
        var working = prompt.Trim();

        // --- A. Extrair Texto da Thumbnail ---
        string? extractedText = null;

        // Padrões: "texto na frente - agora vai", "texto: agora vai", "escrito 'agora vai'", "com titulo ..."
        var textRegex = TextExtractionRegex();
        var textMatch = textRegex.Match(working);
        if (textMatch.Success)
        {
            extractedText = textMatch.Groups["txt"].Value.Trim(' ', '"', '\'', '-', ':', '.', '!');
            working = working.Remove(textMatch.Index, textMatch.Length).Trim(' ', ',', '-', '.');
        }
        else
        {
            var quoted = QuotedTextRegex().Match(working);
            if (quoted.Success)
            {
                extractedText = quoted.Groups["txt"].Value.Trim();
                working = working.Remove(quoted.Index, quoted.Length).Trim(' ', ',', '-', '.');
            }
        }

        // --- B. Extrair Fundo / Cenário ---
        var lower = prompt.ToLowerInvariant();
        string bgPrompt = "Cenário dramático de estúdio com iluminação cinematográfica";
        string mood = "studio";
        string primaryHex = "#4F46E5";
        string secondaryHex = "#06B6D4";

        var bgMatch = BackgroundPhraseRegex().Match(working);
        if (bgMatch.Success)
        {
            bgPrompt = bgMatch.Value.Trim(' ', ',', '.');
        }

        if (ContainsAny(lower, "explos", "fogo", "fire", "lava", "chama", "explosion", "bomba"))
        {
            mood = "explosion";
            primaryHex = "#FF4500";
            secondaryHex = "#FFB703";
            if (!bgMatch.Success) bgPrompt = "Explosão cinematográfica ardente com faíscas e fumaça ao fundo";
        }
        else if (ContainsAny(lower, "neon", "cyber", "gamer", "futur", "tech", "espac", "galax"))
        {
            mood = "neon";
            primaryHex = "#7C3AED";
            secondaryHex = "#06B6D4";
            if (!bgMatch.Success) bgPrompt = "Cenário neon cyberpunk com luzes vibrantes";
        }
        else if (ContainsAny(lower, "nature", "floresta", "praia", "sol", "campo", "estadio", "futebol", "gramado"))
        {
            mood = "stadium";
            primaryHex = "#059669";
            secondaryHex = "#0EA5E9";
            if (!bgMatch.Success) bgPrompt = "Cenário aberto vibrante com iluminação natural";
        }
        else if (ContainsAny(lower, "luxo", "ouro", "gold", "dourad", "premium", "vip"))
        {
            mood = "luxury";
            primaryHex = "#D97706";
            secondaryHex = "#1E1B4B";
            if (!bgMatch.Success) bgPrompt = "Fundo escuro de luxo com brilho dourado";
        }

        // --- C. Extrair Personagens / Elementos em Primeiro Plano ---
        var subjectRaw = working;
        if (bgMatch.Success)
            subjectRaw = subjectRaw.Replace(bgMatch.Value, " ", StringComparison.OrdinalIgnoreCase);

        subjectRaw = CleanupPrefixRegex().Replace(subjectRaw, " ").Trim(' ', ',', '-', '.');

        var subjects = new List<PlannedSubjectSlot>();
        if (!string.IsNullOrWhiteSpace(subjectRaw))
        {
            // Se houver "X e Y" (ex.: "messi e CR7 segurando cada um uma pizza"), sugere até 2 slots posicionados esquerda/direita
            var dualMatch = DualSubjectRegex().Match(subjectRaw);
            if (dualMatch.Success)
            {
                var leftName = dualMatch.Groups["a"].Value.Trim();
                var rightName = dualMatch.Groups["b"].Value.Trim();
                var sharedAction = dualMatch.Groups["rest"].Value.Trim();
                var suffix = string.IsNullOrWhiteSpace(sharedAction) ? string.Empty : $" ({sharedAction})";

                subjects.Add(new PlannedSubjectSlot(
                    Id: "subj_1",
                    Label: Capitalize(leftName),
                    Prompt: $"{leftName}{suffix}",
                    SuggestedXPercent: 28,
                    SuggestedYPercent: 56,
                    SuggestedScalePercent: 72,
                    RemoveBackgroundRecommended: true));

                subjects.Add(new PlannedSubjectSlot(
                    Id: "subj_2",
                    Label: Capitalize(rightName),
                    Prompt: $"{rightName}{suffix}",
                    SuggestedXPercent: 72,
                    SuggestedYPercent: 56,
                    SuggestedScalePercent: 72,
                    RemoveBackgroundRecommended: true));
            }
            else
            {
                subjects.Add(new PlannedSubjectSlot(
                    Id: "subj_1",
                    Label: "Personagem / Produto Principal",
                    Prompt: subjectRaw,
                    SuggestedXPercent: 50,
                    SuggestedYPercent: 56,
                    SuggestedScalePercent: 78,
                    RemoveBackgroundRecommended: true));
            }
        }
        else
        {
            subjects.Add(new PlannedSubjectSlot(
                Id: "subj_1",
                Label: "Elemento Principal",
                Prompt: prompt,
                SuggestedXPercent: 50,
                SuggestedYPercent: 56,
                SuggestedScalePercent: 75,
                RemoveBackgroundRecommended: true));
        }

        // --- D. Montar Camada(s) de Texto no Estilo Instagram Reels ---
        var texts = new List<PlannedTextLayer>();
        var finalHeadline = string.IsNullOrWhiteSpace(extractedText) ? "DESTAQUE" : extractedText.ToUpperInvariant();
        texts.Add(new PlannedTextLayer(
            Id: "txt_1",
            Text: finalHeadline,
            ReelsStylePreset: mood == "explosion" ? "impact" : "pill",
            TextColorHex: "#FFFFFF",
            BackgroundColorHex: mood == "explosion" ? "#DC2626" : "#4F46E5",
            StrokeColorHex: "#0B0F19",
            FontSize: 76,
            XPercent: 50,
            YPercent: 80,
            Uppercase: true));

        return new FactoredPromptResult(bgPrompt, mood, primaryHex, secondaryHex, subjects, texts);
    }

    private async Task<FactoredPromptResult?> TryDecomposeWithGeminiAsync(string prompt, CancellationToken ct)
    {
        try
        {
            var apiKey = _runtimeConfig.GeminiApiKey;
            if (string.IsNullOrWhiteSpace(apiKey)) return null;

            var url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key={Uri.EscapeDataString(apiKey)}";
            var instruction = $$"""
                Decompose the user's thumbnail request into strict JSON with keys:
                {"backgroundPrompt":"...","themeMood":"explosion|neon|stadium|luxury|studio","primaryColor":"#RRGGBB","secondaryColor":"#RRGGBB","subjects":[{"label":"...","prompt":"..."}],"texts":["..."]}.
                Max 3 subjects, max 2 texts. Keep texts concise and punchy. User request: {{prompt}}
                """;

            var payload = new
            {
                contents = new[] { new { parts = new[] { new { text = instruction } } } },
                generationConfig = new { responseMimeType = "application/json" }
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var res = await _httpClient.PostAsync(url, content, ct);
            if (!res.IsSuccessStatusCode) return null;

            var body = await res.Content.ReadAsStringAsync(ct);
            using var outer = JsonDocument.Parse(body);
            var rawJson = outer.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString();

            if (string.IsNullOrWhiteSpace(rawJson)) return null;

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var bg = root.TryGetProperty("backgroundPrompt", out var bgEl) ? bgEl.GetString() ?? prompt : prompt;
            var mood = root.TryGetProperty("themeMood", out var mEl) ? mEl.GetString() ?? "studio" : "studio";
            var c1 = root.TryGetProperty("primaryColor", out var c1El) ? c1El.GetString() ?? "#4F46E5" : "#4F46E5";
            var c2 = root.TryGetProperty("secondaryColor", out var c2El) ? c2El.GetString() ?? "#06B6D4" : "#06B6D4";

            var subjects = new List<PlannedSubjectSlot>();
            if (root.TryGetProperty("subjects", out var subsEl) && subsEl.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                var total = Math.Min(3, subsEl.GetArrayLength());
                foreach (var s in subsEl.EnumerateArray().Take(3))
                {
                    idx++;
                    var lbl = s.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? $"Camada {idx}" : $"Camada {idx}";
                    var pr = s.TryGetProperty("prompt", out var pEl) ? pEl.GetString() ?? lbl : lbl;
                    var xPct = total == 1 ? 50 : total == 2 ? (idx == 1 ? 28 : 72) : (idx == 1 ? 22 : idx == 2 ? 50 : 78);
                    subjects.Add(new PlannedSubjectSlot($"subj_{idx}", lbl, pr, xPct, 56, 72, true));
                }
            }

            var texts = new List<PlannedTextLayer>();
            if (root.TryGetProperty("texts", out var txtsEl) && txtsEl.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var t in txtsEl.EnumerateArray().Take(2))
                {
                    var val = t.GetString();
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    idx++;
                    texts.Add(new PlannedTextLayer(
                        $"txt_{idx}",
                        val.Trim().ToUpperInvariant(),
                        idx == 1 ? "impact" : "pill",
                        "#FFFFFF",
                        c1,
                        "#0B0F19",
                        idx == 1 ? 76 : 44,
                        50,
                        idx == 1 ? 80 : 18,
                        true));
                }
            }

            if (subjects.Count == 0 || texts.Count == 0)
                return null;

            return new FactoredPromptResult(bg, mood, c1, c2, subjects, texts);
        }
        catch
        {
            return null;
        }
    }

    public static byte[] RenderProceduralBackground(int width, int height, string mood, string primaryHex, string secondaryHex)
    {
        var c1 = ParseHex(primaryHex, new Rgba32(79, 70, 229, 255));
        var c2 = ParseHex(secondaryHex, new Rgba32(6, 182, 212, 255));
        var darkBase = mood == "explosion"
            ? new Rgba32(18, 6, 4, 255)
            : new Rgba32(11, 15, 25, 255);

        using var img = new Image<Rgba32>(width, height);
        var cx = width * 0.5f;
        var cy = mood == "explosion" ? height * 0.52f : height * 0.42f;
        var maxDist = MathF.Sqrt(cx * cx + cy * cy);

        img.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < height; y++)
            {
                var row = accessor.GetRowSpan(y);
                var ny = (float)y / height;
                for (var x = 0; x < width; x++)
                {
                    var nx = (float)x / width;
                    var dx = x - cx;
                    var dy = y - cy;
                    var dist = MathF.Sqrt(dx * dx + dy * dy) / maxDist;
                    var angle = MathF.Atan2(dy, dx);

                    float radial;
                    if (mood == "explosion")
                    {
                        // Explosão radial cinematográfica com raios de choque e núcleo incandescente
                        var rays = 0.5f + 0.5f * MathF.Sin(angle * 18f + dist * 6f);
                        var core = MathF.Exp(-dist * dist * 5.2f);
                        var burst = MathF.Exp(-dist * 2.1f) * (0.72f + 0.28f * rays);
                        radial = Math.Clamp(core * 1.15f + burst * 0.85f, 0f, 1f);

                        var r = (byte)Math.Clamp(darkBase.R + c1.R * burst + c2.R * core * 1.2f, 0, 255);
                        var g = (byte)Math.Clamp(darkBase.G + c1.G * burst * 0.85f + c2.G * core * 1.1f, 0, 255);
                        var b = (byte)Math.Clamp(darkBase.B + c1.B * burst * 0.4f + 220f * core * core, 0, 255);
                        row[x] = new Rgba32(r, g, b, 255);
                    }
                    else
                    {
                        // Degradê diagonal moderno + glow radial + vinheta cinematográfica
                        var diag = Math.Clamp(nx * 0.65f + ny * 0.35f, 0f, 1f);
                        radial = MathF.Exp(-dist * dist * 2.6f);
                        var vignette = Math.Clamp(1.15f - dist * 0.65f, 0.25f, 1f);

                        var mixR = c1.R * (1f - diag) + c2.R * diag;
                        var mixG = c1.G * (1f - diag) + c2.G * diag;
                        var mixB = c1.B * (1f - diag) + c2.B * diag;

                        var r = (byte)Math.Clamp((darkBase.R * 0.45f + mixR * (0.55f + radial * 0.45f)) * vignette, 0, 255);
                        var g = (byte)Math.Clamp((darkBase.G * 0.45f + mixG * (0.55f + radial * 0.45f)) * vignette, 0, 255);
                        var b = (byte)Math.Clamp((darkBase.B * 0.45f + mixB * (0.55f + radial * 0.45f)) * vignette, 0, 255);
                        row[x] = new Rgba32(r, g, b, 255);
                    }
                }
            }
        });

        using var ms = new MemoryStream();
        img.SaveAsWebp(ms);
        return ms.ToArray();
    }

    private static Rgba32 ParseHex(string hex, Rgba32 fallback)
    {
        try
        {
            var clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6)
            {
                return new Rgba32(
                    Convert.ToByte(clean[..2], 16),
                    Convert.ToByte(clean[2..4], 16),
                    Convert.ToByte(clean[4..6], 16),
                    255);
            }
        }
        catch { }
        return fallback;
    }

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

    private static string Capitalize(string s) =>
        string.IsNullOrWhiteSpace(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];

    [GeneratedRegex(@"(?:com\s+o\s+|com\s+)?(?:texto|t[ií]tulo|frase|escrito|text|title)(?:\s+(?:na\s+frente|em\s+destaque|no\s+topo|em\s+baixo|grande))?\s*[:\-–—]\s*(?<txt>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TextExtractionRegex();

    [GeneratedRegex(@"[""“'](?<txt>[^""”']{2,60})[""”']")]
    private static partial Regex QuotedTextRegex();

    [GeneratedRegex(@"(?:uma?\s+)?[^,\.]*?(?:ao\s+fundo|de\s+fundo|no\s+fundo|in\s+the\s+background|en\s+el\s+fondo)", RegexOptions.IgnoreCase)]
    private static partial Regex BackgroundPhraseRegex();

    [GeneratedRegex(@"\b(?:quero|gere|criar|crie|fa[çc]a|uma?|thumbnail|thumb|miniatura|capa|com|de|na\s+frente|e\s+com)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CleanupPrefixRegex();

    [GeneratedRegex(@"^(?<a>[A-Za-zÀ-ÿ0-9]{2,24})\s+(?:e|and|y)\s+(?<b>[A-Za-zÀ-ÿ0-9]{2,24})(?<rest>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex DualSubjectRegex();
}
