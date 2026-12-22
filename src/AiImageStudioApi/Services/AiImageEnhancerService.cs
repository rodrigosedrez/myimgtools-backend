using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiImageStudioApi.Models;
using Domain.Enums;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace AiImageStudioApi.Services;

public interface IAiImageEnhancerService
{
    (int Width, int Height) GetDimensions(byte[] imageBytes);
    Task<bool> IsLocalNeuralEngineHealthyAsync(CancellationToken ct = default);
    Task<AiEnhancementResult> RemoveBackgroundAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        bool addStudioShadow,
        bool allowDevFallback,
        int tolerance = 38,
        string? neuralModel = null,
        CancellationToken ct = default,
        string? preferredProvider = null);

    Task<AiEnhancementResult> CreateThumbnailAsync(
        byte[] baseImageBytes,
        byte[]? overlayImageBytes,
        string? overlayFileName,
        bool removeOverlayBackground,
        int width,
        int height,
        ImageFormat outputFormat,
        string overlayPosition,
        int overlayScalePercent,
        int tolerance,
        bool allowDevFallback,
        string? neuralModel = null,
        CancellationToken ct = default,
        string? preferredBgProvider = null);

    Task<AiEnhancementResult> UpscaleAsync(
        byte[] sourceBytes,
        string contentType,
        int scaleFactor,
        bool allowDevFallback,
        CancellationToken ct = default);

    Task<AiEnhancementResult> EditWithPromptAsync(
        byte[] sourceBytes,
        string contentType,
        string prompt,
        bool allowDevFallback,
        CancellationToken ct = default);

    Task<AiEnhancementResult> GenerateContextualBackgroundAsync(
        byte[] sourceBytes,
        string fileName,
        string contextPrompt,
        string? neuralModel = null,
        bool addShadow = true,
        bool allowDevFallback = true,
        CancellationToken ct = default);

    Task<AiEnhancementResult> GenerateEcommerceProductShotAsync(
        byte[] sourceBytes,
        string fileName,
        string scenePreset,
        string? customScenePrompt,
        int targetWidth,
        int targetHeight,
        string? preferredProvider = null,
        CancellationToken ct = default);
}

public sealed class AiImageEnhancerService : IAiImageEnhancerService
{
    private readonly HttpClient _httpClient;
    private readonly IAiStudioRuntimeConfig _config;
    private readonly ICloudflareWorkersAiImageService? _cloudflareAi;

    public AiImageEnhancerService(
        HttpClient httpClient,
        IAiStudioRuntimeConfig config,
        ICloudflareWorkersAiImageService? cloudflareAi = null)
    {
        _httpClient = httpClient;
        _config = config;
        _cloudflareAi = cloudflareAi;
        _httpClient.Timeout = TimeSpan.FromSeconds(180);
    }

    public async Task<bool> IsLocalNeuralEngineHealthyAsync(CancellationToken ct = default)
    {
        if (!_config.LocalNeuralConfigured) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var res = await _httpClient.GetAsync($"{_config.LocalNeuralEngineUrl.TrimEnd('/')}/health", cts.Token);
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public (int Width, int Height) GetDimensions(byte[] imageBytes)
    {
        try
        {
            var info = Image.Identify(imageBytes);
            if (info is not null)
                return (info.Width, info.Height);
        }
        catch
        {
            // Formatos fora do ImageSharp (ex.: AVIF, HEIC, ICO, SVG) serão normalizados ou tratados como 0x0
        }

        return (0, 0);
    }

    public static async Task<byte[]> EnsureImageSharpReadableAsync(byte[] sourceBytes, string fileName, CancellationToken ct = default)
    {
        try
        {
            if (Image.Identify(sourceBytes) is not null)
                return sourceBytes;
        }
        catch
        {
            // Tenta transcodificação automática via FFmpeg para PNG (suporta AVIF, HEIC, WebP animado, ICO, etc.)
        }

        var tmpDir = Path.Combine(Path.GetTempPath(), $"myimg_norm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 10) ext = ".img";
            var inPath = Path.Combine(tmpDir, $"input{ext}");
            var outPath = Path.Combine(tmpDir, "output.png");
            await File.WriteAllBytesAsync(inPath, sourceBytes, ct);

            using var proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = $"-y -loglevel error -i \"{inPath}\" -frames:v 1 \"{outPath}\"",
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            await proc.WaitForExitAsync(cts.Token);

            if (proc.ExitCode == 0 && File.Exists(outPath))
            {
                var pngBytes = await File.ReadAllBytesAsync(outPath, ct);
                if (pngBytes.Length > 64)
                    return pngBytes;
            }
        }
        catch
        {
            // Se FFmpeg também não conseguir, mantém os bytes originais para retornar 400 limpo
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        return sourceBytes;
    }

    // 1. Remoção de Fundo Multi-IA (controlada em tempo real pelo menu Configurações do Admin)
    public async Task<AiEnhancementResult> RemoveBackgroundAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        bool addStudioShadow,
        bool allowDevFallback,
        int tolerance = 38,
        string? neuralModel = null,
        CancellationToken ct = default,
        string? preferredProvider = null)
    {
        var provider = (preferredProvider ?? string.Empty).Trim().ToLowerInvariant();

        // Mapeamento direto da IA selecionada pelo Administrador
        AiEnhancementResult? primaryResult = provider switch
        {
            "isnet-local" or "birefnet-local" => _config.LocalNeuralConfigured
                ? await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, backgroundColorHex, "isnet-general-use", ct)
                : Failed("IS-Net Neural Local", "Motor neural local não configurado."),
            "u2net-human-local" => _config.LocalNeuralConfigured
                ? await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, backgroundColorHex, "u2net_human_seg", ct)
                : Failed("U²-Net Pessoas & Retratos Local", "Motor neural local não configurado."),
            "u2net-local" => _config.LocalNeuralConfigured
                ? await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, backgroundColorHex, "u2net", ct)
                : Failed("U²-Net Neural Local", "Motor neural local não configurado."),
            "silueta-local" => _config.LocalNeuralConfigured
                ? await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, backgroundColorHex, "silueta", ct)
                : Failed("Silueta Neural Local", "Motor neural local não configurado."),
            "u2netp-local" => _config.LocalNeuralConfigured
                ? await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, backgroundColorHex, "u2netp", ct)
                : Failed("U²-Netp Neural Local", "Motor neural local não configurado."),
            "fal-birefnet" => await RemoveBackgroundWithFalBiRefNetAsync(sourceBytes, fileName, backgroundColorHex, ct),
            "google-gemini-bg" => await RemoveBackgroundWithGeminiAsync(sourceBytes, fileName, backgroundColorHex, ct),
            "photoroom-v2" => await RemoveBackgroundWithPhotoroomAsync(sourceBytes, fileName, backgroundColorHex, addStudioShadow, ct),
            _ => null
        };

        if (primaryResult is { Succeeded: true })
            return primaryResult;

        // Se nenhum provedor explícito foi passado, usa a ordem padrão estável: Photoroom (se configurado) -> IS-Net/model local
        if (primaryResult is null)
        {
            if (_config.PhotoroomConfigured)
            {
                var pr = await RemoveBackgroundWithPhotoroomAsync(sourceBytes, fileName, backgroundColorHex, addStudioShadow, ct);
                if (pr.Succeeded) return pr;
            }

            if (_config.LocalNeuralConfigured)
            {
                var defaultModel = string.IsNullOrWhiteSpace(neuralModel) ? "isnet-general-use" : neuralModel;
                var neuralResult = await RemoveBackgroundWithLocalNeuralEngineAsync(
                    sourceBytes, fileName, backgroundColorHex, defaultModel, ct);
                if (neuralResult.Succeeded)
                    return neuralResult;
                primaryResult = neuralResult;
            }
        }
        else if (allowDevFallback && _config.LocalNeuralConfigured && provider != "isnet-local")
        {
            // Se a IA escolhida falhou (ex.: chave ausente ou timeout), faz fallback automático seguro para IS-Net Local
            var fallbackNeural = await RemoveBackgroundWithLocalNeuralEngineAsync(
                sourceBytes, fileName, backgroundColorHex, "isnet-general-use", ct);
            if (fallbackNeural.Succeeded)
                return fallbackNeural with
                {
                    Note = $"{fallbackNeural.Note} (Fallback automático: {primaryResult.ProviderUsed} indisponível: {primaryResult.ErrorMessage})"
                };
        }

        if (!allowDevFallback)
            return primaryResult ?? Failed("Motor de Remoção de Fundo", "Nenhum provedor de remoção de fundo disponível.");

        return await RemoveBackgroundTransparentLocalAsync(sourceBytes, backgroundColorHex, tolerance, ct);
    }

    private async Task<AiEnhancementResult> RemoveBackgroundWithPhotoroomAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        bool addStudioShadow,
        CancellationToken ct)
    {
        if (!_config.PhotoroomConfigured)
            return Failed("Photoroom API v2", "Chave PHOTOROOM_API_KEY não configurada no servidor.");

        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(sourceBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "imageFile", fileName);
            form.Add(new StringContent("true"), "removeBackground");

            if (!string.IsNullOrWhiteSpace(backgroundColorHex))
                form.Add(new StringContent(backgroundColorHex.Trim().TrimStart('#')), "background.color");

            if (addStudioShadow)
                form.Add(new StringContent("ai.soft"), "shadow.mode");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.PhotoroomBaseUrl.TrimEnd('/')}/v2/edit")
            {
                Content = form
            };
            req.Headers.Add("x-api-key", _config.PhotoroomApiKey);

            using var res = await _httpClient.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync(ct);
                return Failed("Photoroom API v2", $"Photoroom retornou HTTP {(int)res.StatusCode}: {Truncate(err, 220)}");
            }

            var outBytes = await res.Content.ReadAsByteArrayAsync(ct);
            var (w, h) = GetDimensions(outBytes);

            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: outBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: "Photoroom API v2",
                IsDevFallback: false,
                Note: string.IsNullOrWhiteSpace(backgroundColorHex)
                    ? "Fundo 100% translúcido (PNG transparente) gerado via Photoroom IA."
                    : $"Fundo removido e preenchido com {backgroundColorHex} via Photoroom IA.");
        }
        catch (Exception ex)
        {
            return Failed("Photoroom API v2", $"Erro ao chamar Photoroom API: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> RemoveBackgroundWithFalBiRefNetAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        CancellationToken ct)
    {
        if (!_config.FalAiConfigured)
            return Failed("fal.ai BiRefNet GPU Pro", "Chave FAL_AI_API_KEY não configurada no servidor.");

        try
        {
            var dataUri = $"data:image/png;base64,{Convert.ToBase64String(sourceBytes)}";
            var payload = new
            {
                image_url = dataUri,
                model = "General Use (Light)",
                operating_resolution = "1024x1024",
                output_format = "png"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://fal.run/fal-ai/birefnet")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");

            using var res = await _httpClient.SendAsync(req, ct);
            var rawJson = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                return Failed("fal.ai BiRefNet GPU Pro", $"fal.ai retornou HTTP {(int)res.StatusCode}: {Truncate(rawJson, 200)}");

            using var doc = JsonDocument.Parse(rawJson);
            string? outUrl = null;
            if (doc.RootElement.TryGetProperty("image", out var imgEl) && imgEl.TryGetProperty("url", out var urlEl))
                outUrl = urlEl.GetString();

            if (string.IsNullOrWhiteSpace(outUrl))
                return Failed("fal.ai BiRefNet GPU Pro", "fal.ai não retornou URL da imagem recortada.");

            var pngBytes = await _httpClient.GetByteArrayAsync(outUrl, ct);
            byte[] finalBytes = pngBytes;

            if (!string.IsNullOrWhiteSpace(backgroundColorHex) && Color.TryParseHex(backgroundColorHex.Trim(), out var fillColor))
            {
                using var fg = Image.Load<Rgba32>(pngBytes);
                using var composed = new Image<Rgba32>(fg.Width, fg.Height, fillColor);
                composed.Mutate(c => c.DrawImage(fg, new Point(0, 0), 1f));
                using var ms = new MemoryStream();
                await composed.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
                finalBytes = ms.ToArray();
            }

            var (w, h) = GetDimensions(finalBytes);
            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: finalBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: "fal.ai BiRefNet GPU Pro (Nuvem)",
                IsDevFallback: false,
                Note: string.IsNullOrWhiteSpace(backgroundColorHex)
                    ? "Recorte de alta precisão (PNG transparente) gerado via fal.ai BiRefNet GPU."
                    : $"Recorte via fal.ai BiRefNet GPU aplicado sobre fundo {backgroundColorHex}.");
        }
        catch (Exception ex)
        {
            return Failed("fal.ai BiRefNet GPU Pro", $"Erro ao chamar fal.ai BiRefNet: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> RemoveBackgroundWithGeminiAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        CancellationToken ct)
    {
        if (!_config.GeminiConfigured)
            return Failed("Google Gemini Image", "Chave GEMINI_API_KEY não configurada no servidor.");

        try
        {
            var isSolidTarget = !string.IsNullOrWhiteSpace(backgroundColorHex);
            var targetBgDesc = isSolidTarget
                ? $"solid flat {backgroundColorHex} color"
                : "solid pure bright chroma-key green (#00FF00) with zero gradients, zero shadows, and zero artifacts";

            var prompt =
                $"Keep the exact main foreground subject from this image completely untouched (preserve every detail, text, colors, face, and proportions). " +
                $"Completely remove the entire original background and replace it with a uniform {targetBgDesc}.";

            var geminiRes = await EditWithPromptAsync(sourceBytes, "image/png", prompt, allowDevFallback: false, ct);
            if (!geminiRes.Succeeded || geminiRes.OutputBytes is null)
                return Failed("Google Gemini Image", geminiRes.ErrorMessage ?? "Gemini não retornou imagem.");

            byte[] finalBytes = geminiRes.OutputBytes;
            if (!isSolidTarget)
            {
                // Converte o fundo verde chroma-key (#00FF00) gerado pelo Gemini em transparência Alpha=0 real
                using var img = Image.Load<Rgba32>(geminiRes.OutputBytes);
                img.ProcessPixelRows(accessor =>
                {
                    for (var y = 0; y < accessor.Height; y++)
                    {
                        var row = accessor.GetRowSpan(y);
                        for (var x = 0; x < row.Length; x++)
                        {
                            var p = row[x];
                            var greenDominance = p.G - Math.Max(p.R, p.B);
                            if (p.G > 140 && greenDominance > 55)
                            {
                                row[x] = new Rgba32(0, 0, 0, 0);
                            }
                            else if (p.G > 110 && greenDominance > 25)
                            {
                                var alpha = (byte)Math.Clamp(255 - ((greenDominance - 25) * 255 / 30), 0, 255);
                                row[x] = new Rgba32(p.R, Math.Min(p.G, Math.Max(p.R, p.B)), p.B, alpha);
                            }
                        }
                    }
                });
                using var ms = new MemoryStream();
                await img.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
                finalBytes = ms.ToArray();
            }

            var (w, h) = GetDimensions(finalBytes);
            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: finalBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: $"Google Gemini Image ({_config.GeminiImageModel})",
                IsDevFallback: false,
                Note: isSolidTarget
                    ? $"Fundo removido e preenchido com {backgroundColorHex} via Google Gemini Image."
                    : "Fundo removido com transparência via Google Gemini Image.");
        }
        catch (Exception ex)
        {
            return Failed("Google Gemini Image", $"Erro ao remover fundo com Gemini: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> RemoveBackgroundWithLocalNeuralEngineAsync(
        byte[] sourceBytes,
        string fileName,
        string? backgroundColorHex,
        string? neuralModel,
        CancellationToken ct)
    {
        var chosenModel = string.IsNullOrWhiteSpace(neuralModel) ? _config.LocalNeuralDefaultModel : neuralModel.Trim();
        const int maxAttempts = 2;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var form = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(sourceBytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(fileContent, "file", string.IsNullOrWhiteSpace(fileName) ? "image.png" : fileName);
                form.Add(new StringContent(chosenModel), "model");

                using var res = await _httpClient.PostAsync($"{_config.LocalNeuralEngineUrl.TrimEnd('/')}/remove", form, ct);
                if (!res.IsSuccessStatusCode)
                {
                    var err = await res.Content.ReadAsStringAsync(ct);
                    return Failed($"Neural Local ({chosenModel})", $"Motor neural retornou HTTP {(int)res.StatusCode}: {Truncate(err, 200)}");
                }

                var resolvedModel = res.Headers.TryGetValues("X-Neural-Model", out var vals)
                    ? vals.FirstOrDefault() ?? chosenModel
                    : chosenModel;

                var pngBytes = await res.Content.ReadAsByteArrayAsync(ct);
                byte[] finalBytes = pngBytes;

                if (!string.IsNullOrWhiteSpace(backgroundColorHex) && Color.TryParseHex(backgroundColorHex.Trim(), out var fillColor))
                {
                    using var fg = Image.Load<Rgba32>(pngBytes);
                    using var composed = new Image<Rgba32>(fg.Width, fg.Height, fillColor);
                    composed.Mutate(c => c.DrawImage(fg, new Point(0, 0), 1f));
                    using var ms = new MemoryStream();
                    await composed.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
                    finalBytes = ms.ToArray();
                }

                var (w, h) = GetDimensions(finalBytes);
                return new AiEnhancementResult(
                    Succeeded: true,
                    OutputBytes: finalBytes,
                    ContentType: "image/png",
                    FileExtension: ".png",
                    Format: ImageFormat.Png,
                    Width: w,
                    Height: h,
                    ProviderUsed: $"IA Neural Local ({resolvedModel} · ONNX · Custo $0)",
                    IsDevFallback: false,
                    Note: string.IsNullOrWhiteSpace(backgroundColorHex)
                        ? $"Recorte neural de alta precisão (PNG 100% translúcido) via modelo {resolvedModel}."
                        : $"Recorte neural via {resolvedModel} aplicado sobre fundo {backgroundColorHex}.");
            }
            catch (HttpRequestException) when (attempt < maxAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (Exception ex)
            {
                return Failed($"Neural Local ({chosenModel})", $"Falha ao conectar no motor neural local: {ex.Message}");
            }
        }
        return Failed($"Neural Local ({chosenModel})", "Falha temporária ao conectar no motor neural local.");
    }

    // 5. Fotografia Comercial E-commerce (Modo 3: Bria Product Shot fal.ai / Photoroom v2 / Gemini / Estúdio Branco 85%)
    public async Task<AiEnhancementResult> GenerateEcommerceProductShotAsync(
        byte[] sourceBytes,
        string fileName,
        string scenePreset,
        string? customScenePrompt,
        int targetWidth,
        int targetHeight,
        string? preferredProvider = null,
        CancellationToken ct = default)
    {
        var outW = Math.Clamp(targetWidth > 0 ? targetWidth : 1080, 400, 2400);
        var outH = Math.Clamp(targetHeight > 0 ? targetHeight : 1080, 400, 2400);
        var preset = (scenePreset ?? "white_studio").Trim().ToLowerInvariant();
        var provider = (preferredProvider ?? "fal-bria-product-shot").Trim().ToLowerInvariant();

        // Preset "white_studio" ou provedores locais -> Auto-enquadramento 84% + Fundo Branco Puro + Sombra de Contato
        if (preset == "white_studio" || provider is "local-white-studio" or "local-ecommerce-engine")
        {
            if (provider == "photoroom-v2-studio" && _config.PhotoroomConfigured)
            {
                var prWhite = await RemoveBackgroundWithPhotoroomAsync(sourceBytes, fileName, "#FFFFFF", addStudioShadow: true, ct);
                if (prWhite.Succeeded) return prWhite;
            }
            return await BuildWhiteStudioEcommerceShotAsync(sourceBytes, fileName, outW, outH, ct);
        }

        var sceneDesc = ResolveEcommerceSceneDescription(preset, customScenePrompt);

        AiEnhancementResult? res = provider switch
        {
            "fal-bria-product-shot" => await GenerateWithFalBriaProductShotAsync(sourceBytes, fileName, sceneDesc, ct),
            "photoroom-v2-studio" => await GenerateWithPhotoroomSceneAsync(sourceBytes, fileName, sceneDesc, ct),
            "google-gemini-studio" => await GenerateWithGeminiProductShotAsync(sourceBytes, sceneDesc, ct),
            _ => await GenerateWithFalBriaProductShotAsync(sourceBytes, fileName, sceneDesc, ct)
        };

        if (res is { Succeeded: true })
            return res;

        // Fallback inteligente caso a IA primária esteja sem chave ou temporariamente indisponível
        if (provider != "google-gemini-studio" && _config.GeminiConfigured)
        {
            var gemFallback = await GenerateWithGeminiProductShotAsync(sourceBytes, sceneDesc, ct);
            if (gemFallback.Succeeded)
                return gemFallback with { Note = $"{gemFallback.Note} (Fallback automático após {res?.ProviderUsed})" };
        }

        // Último fallback seguro: Estúdio Branco 84% com recorte neural local
        var whiteFallback = await BuildWhiteStudioEcommerceShotAsync(sourceBytes, fileName, outW, outH, ct);
        if (whiteFallback.Succeeded)
            return whiteFallback with { Note = $"{whiteFallback.Note} (Fallback automático: {res?.ErrorMessage})" };

        return res ?? Failed("E-commerce Product Shot IA", "Não foi possível gerar a fotografia comercial.");
    }

    private static string ResolveEcommerceSceneDescription(string preset, string? customPrompt)
    {
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            var cleaned = new string(customPrompt.Trim().Where(c => !char.IsControl(c)).ToArray());
            return $"Commercial studio product photography, {cleaned}, sharp focus on product, realistic soft contact shadow, clean professional lighting";
        }

        return preset switch
        {
            "marble_luxury" => "Commercial product photography placed on a polished white Carrara marble countertop with soft natural window light from the side, realistic contact shadow, bright minimalist luxury background",
            "warm_wood" => "Commercial product photography placed on a warm natural oak wood table with soft sunlight, gentle blurred modern studio background, realistic soft shadow",
            "minimal_podium" => "Commercial product photography placed on a sleek matte beige geometric pedestal podium, warm studio softbox lighting, clean neutral pastel backdrop, realistic contact shadow",
            "lifestyle_nature" => "Commercial product photography on a light stone surface with subtle soft botanical shadows and fresh natural morning sunlight, airy modern e-commerce aesthetic",
            "dark_luxury" => "Commercial luxury product photography on a dark matte slate stone surface with dramatic soft rim studio lighting, subtle reflection and deep realistic shadow",
            _ => "Commercial product photography on a clean bright minimalist studio tabletop with soft diffused studio lighting and realistic contact shadow"
        };
    }

    private async Task<AiEnhancementResult> GenerateWithFalBriaProductShotAsync(
        byte[] sourceBytes,
        string fileName,
        string sceneDescription,
        CancellationToken ct)
    {
        if (!_config.FalAiConfigured)
            return Failed("Bria Product Shot (fal.ai)", "Chave FAL_AI_API_KEY não configurada no servidor.");

        try
        {
            var normalized = await EnsureImageSharpReadableAsync(sourceBytes, fileName, ct);
            var dataUri = $"data:image/png;base64,{Convert.ToBase64String(normalized)}";
            var payload = new
            {
                image_url = dataUri,
                scene_description = sceneDescription,
                placement_type = "automatic",
                optimize_description = true,
                num_results = 1,
                fast = true
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://fal.run/fal-ai/bria/product-shot")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");

            using var res = await _httpClient.SendAsync(req, ct);
            var rawJson = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                return Failed("Bria Product Shot (fal.ai)", $"fal.ai Bria retornou HTTP {(int)res.StatusCode}: {Truncate(rawJson, 200)}");

            using var doc = JsonDocument.Parse(rawJson);
            string? outUrl = null;
            if (doc.RootElement.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
            {
                if (imgs[0].TryGetProperty("url", out var u1)) outUrl = u1.GetString();
            }
            else if (doc.RootElement.TryGetProperty("image", out var imgEl) && imgEl.TryGetProperty("url", out var u2))
            {
                outUrl = u2.GetString();
            }

            if (string.IsNullOrWhiteSpace(outUrl))
                return Failed("Bria Product Shot (fal.ai)", "Bria Product Shot não retornou URL de imagem.");

            var outBytes = await _httpClient.GetByteArrayAsync(outUrl, ct);
            var (w, h) = GetDimensions(outBytes);
            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: outBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: "Bria Product Shot (fal.ai · Preserva 100% do produto)",
                IsDevFallback: false,
                Note: "Fotografia comercial gerada via Bria Product Shot preservando rótulo e geometria originais.");
        }
        catch (Exception ex)
        {
            return Failed("Bria Product Shot (fal.ai)", $"Erro ao chamar Bria Product Shot: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> GenerateWithPhotoroomSceneAsync(
        byte[] sourceBytes,
        string fileName,
        string sceneDescription,
        CancellationToken ct)
    {
        if (!_config.PhotoroomConfigured)
            return Failed("Photoroom API v2 Studio", "Chave PHOTOROOM_API_KEY não configurada no servidor.");

        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(sourceBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "imageFile", fileName);
            form.Add(new StringContent("true"), "removeBackground");
            form.Add(new StringContent("0.1"), "padding");
            form.Add(new StringContent("ai.soft"), "shadow.mode");
            form.Add(new StringContent(sceneDescription), "background.prompt");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.PhotoroomBaseUrl.TrimEnd('/')}/v2/edit")
            {
                Content = form
            };
            req.Headers.Add("x-api-key", _config.PhotoroomApiKey);

            using var res = await _httpClient.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync(ct);
                return Failed("Photoroom API v2 Studio", $"Photoroom retornou HTTP {(int)res.StatusCode}: {Truncate(err, 200)}");
            }

            var outBytes = await res.Content.ReadAsByteArrayAsync(ct);
            var (w, h) = GetDimensions(outBytes);
            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: outBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: "Photoroom API v2 Studio",
                IsDevFallback: false,
                Note: "Fotografia comercial com enquadramento e sombra gerada via Photoroom API v2.");
        }
        catch (Exception ex)
        {
            return Failed("Photoroom API v2 Studio", $"Erro ao chamar Photoroom Studio: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> GenerateWithGeminiProductShotAsync(
        byte[] sourceBytes,
        string sceneDescription,
        CancellationToken ct)
    {
        if (!_config.GeminiConfigured)
            return Failed("Google Gemini Product Studio", "Chave GEMINI_API_KEY não configurada no servidor.");

        var prompt =
            $"Create a high-end commercial e-commerce product photograph using the exact product from this image. " +
            $"CRITICAL: preserve 100% of the product's exact shape, colors, brand logo, and label text without any distortion. " +
            $"Center the product cleanly occupying about 70-80% of the frame. Scene: {sceneDescription}.";

        var gem = await EditWithPromptAsync(sourceBytes, "image/png", prompt, allowDevFallback: false, ct);
        if (!gem.Succeeded) return gem;
        return gem with
        {
            ProviderUsed = $"Google Gemini Product Studio ({_config.GeminiImageModel})",
            Note = "Fotografia comercial gerada via Google Gemini Image."
        };
    }

    private async Task<AiEnhancementResult> BuildWhiteStudioEcommerceShotAsync(
        byte[] sourceBytes,
        string fileName,
        int outW,
        int outH,
        CancellationToken ct)
    {
        var cut = await RemoveBackgroundAsync(
            sourceBytes,
            fileName,
            backgroundColorHex: null,
            addStudioShadow: false,
            allowDevFallback: true,
            tolerance: 36,
            neuralModel: "isnet-general-use",
            ct: ct,
            preferredProvider: "isnet-local");

        if (!cut.Succeeded || cut.OutputBytes is null)
            return Failed("Estúdio Branco Automático", cut.ErrorMessage ?? "Falha ao recortar produto.");

        using var fg = Image.Load<Rgba32>(cut.OutputBytes);

        // 1. Detecta o Bounding Box exato do produto (pixels com alpha > 16)
        int minX = fg.Width, minY = fg.Height, maxX = -1, maxY = -1;
        fg.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    if (row[x].A > 16)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        });

        if (maxX > minX && maxY > minY)
        {
            fg.Mutate(ctx => ctx.Crop(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1)));
        }

        // 2. Auto-enquadramento profissional (ocupa 84% do quadro, padrão Amazon / Mercado Livre)
        var maxProdW = (int)Math.Round(outW * 0.84);
        var maxProdH = (int)Math.Round(outH * 0.84);
        var scale = Math.Min((double)maxProdW / Math.Max(1, fg.Width), (double)maxProdH / Math.Max(1, fg.Height));
        var drawW = Math.Max(1, (int)Math.Round(fg.Width * scale));
        var drawH = Math.Max(1, (int)Math.Round(fg.Height * scale));

        fg.Mutate(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new Size(drawW, drawH),
            Mode = ResizeMode.Stretch,
            Sampler = KnownResamplers.Lanczos3
        }));

        using var canvas = new Image<Rgba32>(outW, outH, Color.White);

        var posX = (outW - drawW) / 2;
        var posY = (outH - drawH) / 2;

        // 3. Sombra elíptica suave de contato sob a base do produto
        var shadowCx = outW / 2f;
        var shadowCy = posY + drawH - Math.Max(4, drawH * 0.02f);
        var shadowRx = Math.Max(20f, drawW * 0.42f);
        var shadowRy = Math.Max(8f, drawH * 0.055f);

        canvas.ProcessPixelRows(accessor =>
        {
            var y0 = Math.Max(0, (int)Math.Floor(shadowCy - shadowRy * 1.4f));
            var y1 = Math.Min(accessor.Height - 1, (int)Math.Ceiling(shadowCy + shadowRy * 1.4f));
            var x0 = Math.Max(0, (int)Math.Floor(shadowCx - shadowRx * 1.4f));
            var x1 = Math.Min(accessor.Width - 1, (int)Math.Ceiling(shadowCx + shadowRx * 1.4f));

            for (var y = y0; y <= y1; y++)
            {
                var row = accessor.GetRowSpan(y);
                var dy = (y - shadowCy) / shadowRy;
                for (var x = x0; x <= x1; x++)
                {
                    var dx = (x - shadowCx) / shadowRx;
                    var distSq = dx * dx + dy * dy;
                    if (distSq < 1.8f)
                    {
                        var strength = MathF.Exp(-distSq * 2.1f) * 0.24f;
                        var v = (byte)Math.Clamp(Math.Round(255f * (1f - strength)), 180, 255);
                        row[x] = new Rgba32(v, v, v, 255);
                    }
                }
            }
        });

        canvas.Mutate(ctx => ctx.DrawImage(fg, new Point(posX, posY), 1f));

        using var ms = new MemoryStream();
        await canvas.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.Rgb }, ct);
        var outBytes = ms.ToArray();

        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: outBytes,
            ContentType: "image/png",
            FileExtension: ".png",
            Format: ImageFormat.Png,
            Width: outW,
            Height: outH,
            ProviderUsed: "Estúdio Branco Automático 84% (IS-Net + Sombra de Contato)",
            IsDevFallback: false,
            Note: "Produto recortado, auto-enquadrado em 84% do quadro com sombra realista e fundo branco puro (#FFFFFF).");
    }

    // 4. Geração de Thumbnail a partir de Vídeo, Imagem ou Mesclagem (Base + Overlay Translúcido)
    public async Task<AiEnhancementResult> CreateThumbnailAsync(
        byte[] baseImageBytes,
        byte[]? overlayImageBytes,
        string? overlayFileName,
        bool removeOverlayBackground,
        int width,
        int height,
        ImageFormat outputFormat,
        string overlayPosition,
        int overlayScalePercent,
        int tolerance,
        bool allowDevFallback,
        string? neuralModel = null,
        CancellationToken ct = default,
        string? preferredBgProvider = null)
    {
        var targetW = Math.Clamp(width, 100, 4096);
        var targetH = Math.Clamp(height, 100, 4096);
        var scalePct = Math.Clamp(overlayScalePercent, 15, 95);

        using var canvas = Image.Load<Rgba32>(baseImageBytes);
        canvas.Mutate(ctx => ctx.Resize(new ResizeOptions
        {
            Size = new Size(targetW, targetH),
            Mode = ResizeMode.Crop,
            Position = AnchorPositionMode.Center,
            Sampler = KnownResamplers.Lanczos3
        }));

        var usedProvider = "AI Studio Thumbnail Engine";
        var isFallback = false;

        if (overlayImageBytes is { Length: > 0 })
        {
            byte[] finalOverlayBytes = overlayImageBytes;

            if (removeOverlayBackground)
            {
                var bgRemoved = await RemoveBackgroundAsync(
                    overlayImageBytes,
                    overlayFileName ?? "overlay.png",
                    backgroundColorHex: null, // 100% translúcido para mesclar perfeitamente!
                    addStudioShadow: false,
                    allowDevFallback: allowDevFallback,
                    tolerance: tolerance,
                    neuralModel: neuralModel,
                    ct: ct,
                    preferredProvider: preferredBgProvider);

                if (bgRemoved.Succeeded && bgRemoved.OutputBytes is not null)
                {
                    finalOverlayBytes = bgRemoved.OutputBytes;
                    usedProvider = $"Thumbnail + {bgRemoved.ProviderUsed}";
                    isFallback = bgRemoved.IsDevFallback;
                }
            }

            using var overlay = Image.Load<Rgba32>(finalOverlayBytes);
            var maxOverlayW = Math.Max(1, (int)Math.Round(targetW * (scalePct / 100.0)));
            var maxOverlayH = Math.Max(1, (int)Math.Round(targetH * (scalePct / 100.0)));

            overlay.Mutate(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(maxOverlayW, maxOverlayH),
                Mode = ResizeMode.Max,
                Sampler = KnownResamplers.Lanczos3
            }));

            var margin = Math.Max(16, Math.Min(targetW, targetH) / 25);
            var pos = (overlayPosition ?? "Right").Trim().ToLowerInvariant();

            var x = pos switch
            {
                "left" or "topleft" or "bottomleft" => margin,
                "center" => (targetW - overlay.Width) / 2,
                _ => targetW - overlay.Width - margin // right / topright / bottomright
            };

            var y = pos switch
            {
                "topleft" or "topright" => margin,
                "bottomleft" or "bottomright" => targetH - overlay.Height - margin,
                _ => (targetH - overlay.Height) / 2
            };

            canvas.Mutate(ctx => ctx.DrawImage(overlay, new Point(Math.Max(0, x), Math.Max(0, y)), 1f));
        }

        using var ms = new MemoryStream();
        string mime;
        string ext;
        var effectiveFormat = outputFormat == ImageFormat.Avif ? ImageFormat.WebP : outputFormat;

        switch (effectiveFormat)
        {
            case ImageFormat.Jpeg:
                await canvas.SaveAsJpegAsync(ms, new JpegEncoder { Quality = 90 }, ct);
                mime = "image/jpeg";
                ext = ".jpg";
                break;
            case ImageFormat.Png:
                await canvas.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);
                mime = "image/png";
                ext = ".png";
                break;
            default:
                await canvas.SaveAsWebpAsync(ms, new WebpEncoder { Quality = 88 }, ct);
                mime = "image/webp";
                ext = ".webp";
                effectiveFormat = ImageFormat.WebP;
                break;
        }

        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: ms.ToArray(),
            ContentType: mime,
            FileExtension: ext,
            Format: effectiveFormat,
            Width: canvas.Width,
            Height: canvas.Height,
            ProviderUsed: usedProvider,
            IsDevFallback: isFallback,
            Note: overlayImageBytes is { Length: > 0 }
                ? $"Thumbnail {canvas.Width}x{canvas.Height} gerada mesclando mídia base + overlay translúcido."
                : $"Thumbnail {canvas.Width}x{canvas.Height} gerada com sucesso.");
    }

    // 2. fal.ai — Upscaling IA 2x / 4x (Real-ESRGAN)
    public async Task<AiEnhancementResult> UpscaleAsync(
        byte[] sourceBytes,
        string contentType,
        int scaleFactor,
        bool allowDevFallback,
        CancellationToken ct = default)
    {
        var scale = scaleFactor == 4 ? 4 : 2;

        if (!_config.FalAiConfigured)
        {
            if (!allowDevFallback)
            {
                return Failed("fal.ai (Real-ESRGAN)", "fal.ai API Key não configurada. Informe a chave no painel ou via FAL_API_KEY.");
            }

            return await SimulateUpscaleAsync(sourceBytes, scale, ct);
        }

        try
        {
            var mime = string.IsNullOrWhiteSpace(contentType) ? "image/png" : contentType;
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(sourceBytes)}";

            var payload = new
            {
                image_url = dataUri,
                scale,
                model = "RealESRGAN_x4plus"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, _config.FalAiUpscaleEndpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");

            using var res = await _httpClient.SendAsync(req, ct);
            var rawJson = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
                return Failed("fal.ai (Real-ESRGAN)", $"fal.ai retornou HTTP {(int)res.StatusCode}: {Truncate(rawJson, 220)}");

            using var doc = JsonDocument.Parse(rawJson);
            var imageUrl = doc.RootElement.TryGetProperty("image", out var imgEl) &&
                           imgEl.TryGetProperty("url", out var urlEl)
                ? urlEl.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(imageUrl))
                return Failed("fal.ai (Real-ESRGAN)", "Resposta da fal.ai não retornou URL da imagem ampliada.");

            var outBytes = await _httpClient.GetByteArrayAsync(imageUrl, ct);
            var (w, h) = GetDimensions(outBytes);

            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: outBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: $"fal.ai Real-ESRGAN ({scale}x)",
                IsDevFallback: false,
                Note: $"Upscaling IA {scale}x concluído via fal.ai.");
        }
        catch (Exception ex)
        {
            return Failed("fal.ai (Real-ESRGAN)", $"Erro ao chamar fal.ai: {ex.Message}");
        }
    }

    // 3. Google Gemini API — Edição Generativa de Imagem por Prompt
    public async Task<AiEnhancementResult> EditWithPromptAsync(
        byte[] sourceBytes,
        string contentType,
        string prompt,
        bool allowDevFallback,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return Failed("Gerador IA", "Informe um prompt descrevendo a edição desejada.");

        // 1. Cloudflare Workers AI (FLUX.1 [schnell] — rápido e econômico) quando configurado e sem Gemini
        if (!_config.GeminiConfigured && _cloudflareAi is { IsConfigured: true })
        {
            var cf = await _cloudflareAi.GenerateImageAsync(prompt.Trim(), steps: 4, ct);
            if (cf.Succeeded && cf.ImageBytes is { Length: > 0 })
            {
                var (cw, ch) = GetDimensions(cf.ImageBytes);
                var isPng = cf.ContentType.Contains("png", StringComparison.OrdinalIgnoreCase);
                return new AiEnhancementResult(
                    Succeeded: true,
                    OutputBytes: cf.ImageBytes,
                    ContentType: cf.ContentType,
                    FileExtension: isPng ? ".png" : ".jpg",
                    Format: isPng ? ImageFormat.Png : ImageFormat.Jpeg,
                    Width: cw,
                    Height: ch,
                    ProviderUsed: cf.ProviderLabel,
                    IsDevFallback: false,
                    Note: $"Imagem gerada via {cf.ProviderLabel}.");
            }
        }

        if (!_config.GeminiConfigured)
        {
            if (!allowDevFallback)
            {
                return Failed("Google Gemini Image", "Gemini API Key não configurada. Informe a chave no painel ou via GEMINI_API_KEY.");
            }

            return await SimulatePromptEditAsync(sourceBytes, prompt, ct);
        }

        try
        {
            var mime = string.IsNullOrWhiteSpace(contentType) ? "image/png" : contentType;
            var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{_config.GeminiImageModel}:generateContent?key={Uri.EscapeDataString(_config.GeminiApiKey)}";

            var payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = new object[]
                        {
                            new { text = prompt.Trim() },
                            new
                            {
                                inline_data = new
                                {
                                    mime_type = mime,
                                    data = Convert.ToBase64String(sourceBytes)
                                }
                            }
                        }
                    }
                },
                generationConfig = new
                {
                    responseModalities = new[] { "TEXT", "IMAGE" }
                }
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var res = await _httpClient.PostAsync(endpoint, content, ct);
            var rawJson = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
                return Failed("Google Gemini Image", $"Gemini API retornou HTTP {(int)res.StatusCode}: {Truncate(rawJson, 220)}");

            return ParseGeminiImageResponse(rawJson, _config.GeminiImageModel);
        }
        catch (Exception ex)
        {
            return Failed("Google Gemini Image", $"Erro ao chamar Gemini API: {ex.Message}");
        }
    }

    public static AiEnhancementResult ParseGeminiImageResponse(string rawJson, string model)
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            return Failed($"Gemini ({model})", "A API Gemini não retornou candidatos de resposta.");

        var parts = candidates[0].GetProperty("content").GetProperty("parts");
        string? note = null;

        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var txt))
                note = txt.GetString();

            var inlineProp = part.TryGetProperty("inlineData", out var camel) ? camel
                : part.TryGetProperty("inline_data", out var snake) ? snake
                : default;

            if (inlineProp.ValueKind == JsonValueKind.Object &&
                inlineProp.TryGetProperty("data", out var dataEl))
            {
                var base64 = dataEl.GetString();
                if (!string.IsNullOrWhiteSpace(base64))
                {
                    var bytes = Convert.FromBase64String(base64);
                    var outMime = inlineProp.TryGetProperty("mimeType", out var m1) ? m1.GetString()
                        : inlineProp.TryGetProperty("mime_type", out var m2) ? m2.GetString()
                        : "image/png";

                    var format = outMime?.Contains("jpeg", StringComparison.OrdinalIgnoreCase) == true ? ImageFormat.Jpeg
                        : outMime?.Contains("webp", StringComparison.OrdinalIgnoreCase) == true ? ImageFormat.WebP
                        : ImageFormat.Png;
                    var ext = format == ImageFormat.Jpeg ? ".jpg" : format == ImageFormat.WebP ? ".webp" : ".png";

                    var info = Image.Identify(bytes);
                    return new AiEnhancementResult(
                        Succeeded: true,
                        OutputBytes: bytes,
                        ContentType: outMime ?? "image/png",
                        FileExtension: ext,
                        Format: format,
                        Width: info?.Width ?? 0,
                        Height: info?.Height ?? 0,
                        ProviderUsed: $"Google Gemini ({model})",
                        IsDevFallback: false,
                        Note: note ?? "Imagem editada com sucesso via Google Gemini IA.");
                }
            }
        }

        return Failed($"Gemini ({model})", "A resposta da Gemini não continha imagem gerada. Verifique se o modelo suporta saída de imagem.");
    }

    // --- Simulações locais em Dev (quando o desenvolvedor ainda não inseriu a chave de API) ---

    // Remoção real de fundo para PNG 100% translúcido (Alpha = 0) via flood-fill conectado às bordas + suavização de contornos
    public static async Task<AiEnhancementResult> RemoveBackgroundTransparentLocalAsync(
        byte[] sourceBytes,
        string? backgroundColorHex,
        int tolerance,
        CancellationToken ct)
    {
        using var img = Image.Load<Rgba32>(sourceBytes);
        var w = img.Width;
        var h = img.Height;
        var tol = Math.Clamp(tolerance, 5, 140);
        var featherTol = tol + 18;

        // Amostra a cor de fundo predominante nos 4 cantos
        var corners = new[]
        {
            img[0, 0],
            img[w - 1, 0],
            img[0, h - 1],
            img[w - 1, h - 1]
        };

        var bgR = (int)corners.Average(c => c.R);
        var bgG = (int)corners.Average(c => c.G);
        var bgB = (int)corners.Average(c => c.B);

        var visited = new bool[w * h];
        var queue = new Queue<(int X, int Y)>();

        void TrySeed(int x, int y)
        {
            var idx = y * w + x;
            if (visited[idx]) return;
            var px = img[x, y];
            if (px.A == 0 || ColorDistance(px, bgR, bgG, bgB) <= featherTol)
            {
                visited[idx] = true;
                queue.Enqueue((x, y));
            }
        }

        // Semeia toda a borda externa da imagem
        for (var x = 0; x < w; x++)
        {
            TrySeed(x, 0);
            TrySeed(x, h - 1);
        }
        for (var y = 0; y < h; y++)
        {
            TrySeed(0, y);
            TrySeed(w - 1, y);
        }

        // BFS flood-fill removendo o fundo conectado às bordas com anti-aliasing suave
        while (queue.Count > 0)
        {
            var (cx, cy) = queue.Dequeue();
            var px = img[cx, cy];
            var dist = ColorDistance(px, bgR, bgG, bgB);

            if (px.A == 0 || dist <= tol)
            {
                img[cx, cy] = new Rgba32(0, 0, 0, 0);
            }
            else if (dist <= featherTol)
            {
                var factor = (dist - tol) / (double)(featherTol - tol);
                var newAlpha = (byte)Math.Clamp((int)Math.Round(px.A * factor), 0, 255);
                img[cx, cy] = new Rgba32(px.R, px.G, px.B, newAlpha);
                continue; // não expande além da borda suavizada
            }
            else
            {
                continue;
            }

            if (cx > 0) TrySeed(cx - 1, cy);
            if (cx + 1 < w) TrySeed(cx + 1, cy);
            if (cy > 0) TrySeed(cx, cy - 1);
            if (cy + 1 < h) TrySeed(cx, cy + 1);
        }

        // Se o usuário pediu explicitamente uma cor de fundo (ex.: #FFFFFF), aplica sobre o recorte transparente;
        // caso contrário mantém 100% translúcido (Alpha = 0) pronto para logo ou mesclagem!
        if (!string.IsNullOrWhiteSpace(backgroundColorHex) &&
            Color.TryParseHex(backgroundColorHex.Trim(), out var fillBg))
        {
            img.Mutate(ctx => ctx.BackgroundColor(fillBg));
        }

        using var ms = new MemoryStream();
        await img.SaveAsPngAsync(ms, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);

        var isTransparent = string.IsNullOrWhiteSpace(backgroundColorHex);
        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: ms.ToArray(),
            ContentType: "image/png",
            FileExtension: ".png",
            Format: ImageFormat.Png,
            Width: img.Width,
            Height: img.Height,
            ProviderUsed: "Recorte Translúcido Local (Configure Photoroom Key para IA avançada)",
            IsDevFallback: true,
            Note: isTransparent
                ? "Fundo removido para PNG 100% translúcido (canal Alpha = 0), pronto para logo ou mesclagem."
                : $"Fundo removido e preenchido com {backgroundColorHex}.");
    }

    private static double ColorDistance(Rgba32 px, int r, int g, int b)
    {
        var dr = px.R - r;
        var dg = px.G - g;
        var db = px.B - b;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    private static async Task<AiEnhancementResult> SimulateUpscaleAsync(byte[] sourceBytes, int scale, CancellationToken ct)
    {
        using var img = Image.Load<Rgba32>(sourceBytes);
        var targetW = Math.Min(img.Width * scale, 4096);
        var targetH = Math.Min(img.Height * scale, 4096);

        img.Mutate(ctx => ctx
            .Resize(targetW, targetH, KnownResamplers.Lanczos3)
            .GaussianSharpen(0.8f));

        using var ms = new MemoryStream();
        await img.SaveAsPngAsync(ms, new PngEncoder(), ct);

        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: ms.ToArray(),
            ContentType: "image/png",
            FileExtension: ".png",
            Format: ImageFormat.Png,
            Width: img.Width,
            Height: img.Height,
            ProviderUsed: $"Dev Simulation {scale}x (fal.ai Key não configurada)",
            IsDevFallback: true,
            Note: $"Modo simulação Dev ({scale}x Lanczos3 + nitidez). Informe sua fal.ai API Key para Real-ESRGAN IA real.");
    }

    private static async Task<AiEnhancementResult> SimulatePromptEditAsync(byte[] sourceBytes, string prompt, CancellationToken ct)
    {
        using var img = Image.Load<Rgba32>(sourceBytes);
        img.Mutate(ctx => ctx.Brightness(1.06f).Contrast(1.08f).Saturate(1.08f));

        using var ms = new MemoryStream();
        await img.SaveAsPngAsync(ms, new PngEncoder(), ct);

        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: ms.ToArray(),
            ContentType: "image/png",
            FileExtension: ".png",
            Format: ImageFormat.Png,
            Width: img.Width,
            Height: img.Height,
            ProviderUsed: "Dev Simulation (Gemini Key não configurada)",
            IsDevFallback: true,
            Note: $"Modo simulação Dev para o prompt \"{Truncate(prompt, 80)}\". Informe sua Gemini API Key para edição generativa real.");
    }

    // 5. Pipeline Híbrido: Recorte com BiRefNet Lite + Geração de Fundo Contextualizado por IA + Composição Fiel
    public async Task<AiEnhancementResult> GenerateContextualBackgroundAsync(
        byte[] sourceBytes,
        string fileName,
        string contextPrompt,
        string? neuralModel = null,
        bool addShadow = true,
        bool allowDevFallback = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(contextPrompt))
            return Failed("Cenário Contextual IA", "Informe o contexto desejado para o fundo (ex.: mesa de mármore com luz natural).");

        var chosenModel = string.IsNullOrWhiteSpace(neuralModel) ? "birefnet-general-lite" : neuralModel.Trim();

        // ETAPA 1: Recorte fiel do objeto/produto com BiRefNet Lite (mantém 100% do produto intacto)
        AiEnhancementResult cutout;
        if (_config.LocalNeuralConfigured)
        {
            cutout = await RemoveBackgroundWithLocalNeuralEngineAsync(sourceBytes, fileName, null, chosenModel, ct);
            if (!cutout.Succeeded && allowDevFallback)
                cutout = await RemoveBackgroundTransparentLocalAsync(sourceBytes, null, 38, ct);
        }
        else if (allowDevFallback)
        {
            cutout = await RemoveBackgroundTransparentLocalAsync(sourceBytes, null, 38, ct);
        }
        else
        {
            return Failed("BiRefNet Lite", "Motor neural local (BiRefNet Lite) indisponível para recorte.");
        }

        if (!cutout.Succeeded || cutout.OutputBytes is null)
            return Failed("BiRefNet Lite", cutout.ErrorMessage ?? "Falha ao recortar o objeto com BiRefNet Lite.");

        using var foreground = Image.Load<Rgba32>(cutout.OutputBytes);
        var width = foreground.Width;
        var height = foreground.Height;

        byte[]? generatedBgBytes = null;
        string bgProvider = string.Empty;
        bool isFallbackBg = false;

        // ETAPA 2A: Google Gemini gera o cenário de fundo vazio (preservando 100% do recorte BiRefNet por cima)
        if (_config.GeminiConfigured)
        {
            var geminiBg = await GenerateEmptyContextBackgroundWithGeminiAsync(contextPrompt, ct);
            if (geminiBg.Succeeded && geminiBg.OutputBytes is not null)
            {
                generatedBgBytes = geminiBg.OutputBytes;
                bgProvider = $"BiRefNet ({chosenModel}) + Google Gemini ({_config.GeminiImageModel})";
            }
        }

        // ETAPA 2B: Fallback para Cloudflare Workers AI (FLUX.1 [schnell]) quando Gemini não estiver configurado ou falhar
        if (generatedBgBytes is null && _cloudflareAi is { IsConfigured: true })
        {
            var cfPrompt = $"Empty background scene for product photography: {contextPrompt.Trim()}. No main product in the center, realistic lighting, ultra detailed, no text, no watermark.";
            var cfBg = await _cloudflareAi.GenerateImageAsync(cfPrompt, steps: 4, ct);
            if (cfBg.Succeeded && cfBg.ImageBytes is { Length: > 0 })
            {
                generatedBgBytes = cfBg.ImageBytes;
                bgProvider = $"BiRefNet ({chosenModel}) + {cfBg.ProviderLabel}";
            }
        }
        // ETAPA 2C: Photoroom API v2 (background.prompt)
        else if (generatedBgBytes is null && _config.PhotoroomConfigured)
        {
            var prResult = await GenerateContextBackgroundWithPhotoroomAsync(cutout.OutputBytes, fileName, contextPrompt, addShadow, ct);
            if (prResult.Succeeded)
                return prResult;

            if (!allowDevFallback)
                return prResult;

            bgProvider = $"BiRefNet ({chosenModel}) + Cenário Contextual Local (Photoroom falhou)";
            isFallbackBg = true;
        }
        else if (generatedBgBytes is null)
        {
            if (!allowDevFallback)
                return Failed("Cenário Contextual IA", "Configure CLOUDFLARE_AI_API_TOKEN, GEMINI_API_KEY ou PHOTOROOM_API_KEY no .env para geração generativa em nuvem.");

            bgProvider = $"BiRefNet ({chosenModel}) + Cenário Contextual Local ($0 — adicione CLOUDFLARE_AI_API_TOKEN para FLUX.1)";
            isFallbackBg = true;
        }

        // ETAPA 3: Composição final (Fundo IA ou Procedural + Sombra suave de contato + Recorte BiRefNet Lite 100% fiel)
        using var canvas = generatedBgBytes is not null
            ? Image.Load<Rgba32>(generatedBgBytes)
            : BuildProceduralContextBackdrop(width, height, contextPrompt);

        if (canvas.Width != width || canvas.Height != height)
        {
            canvas.Mutate(c => c.Resize(new ResizeOptions
            {
                Size = new Size(width, height),
                Mode = ResizeMode.Crop,
                Position = AnchorPositionMode.Center,
                Sampler = KnownResamplers.Lanczos3
            }));
        }

        if (addShadow)
        {
            DrawSoftContactShadow(canvas, foreground);
        }

        canvas.Mutate(c => c.DrawImage(foreground, new Point(0, 0), 1f));

        using var outMs = new MemoryStream();
        await canvas.SaveAsPngAsync(outMs, new PngEncoder { ColorType = PngColorType.RgbWithAlpha }, ct);

        return new AiEnhancementResult(
            Succeeded: true,
            OutputBytes: outMs.ToArray(),
            ContentType: "image/png",
            FileExtension: ".png",
            Format: ImageFormat.Png,
            Width: canvas.Width,
            Height: canvas.Height,
            ProviderUsed: bgProvider,
            IsDevFallback: isFallbackBg,
            Note: isFallbackBg
                ? $"Objeto recortado com {chosenModel} e composto sobre cenário contextual local para \"{Truncate(contextPrompt, 90)}\". Configure GEMINI_API_KEY ou PHOTOROOM_API_KEY para fundo fotorrealista generativo."
                : $"Objeto recortado com {chosenModel} (100% fiel) e composto sobre cenário IA gerado para \"{Truncate(contextPrompt, 90)}\".");
    }

    private async Task<AiEnhancementResult> GenerateEmptyContextBackgroundWithGeminiAsync(string contextPrompt, CancellationToken ct)
    {
        try
        {
            var model = _config.GeminiImageModel;
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(_config.GeminiApiKey)}";

            var fullPrompt =
                $"Create a high-resolution, photorealistic commercial product photography background scene with NO product in the center, ready to place a cutout product on the surface. Context requested: {contextPrompt}. Soft studio lighting, realistic perspective and depth of field.";

            var body = new
            {
                contents = new[]
                {
                    new { parts = new object[] { new { text = fullPrompt } } }
                },
                generationConfig = new { responseModalities = new[] { "TEXT", "IMAGE" } }
            };

            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await _httpClient.PostAsync(url, content, ct);
            var raw = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
                return Failed("Google Gemini", $"Gemini retornou HTTP {(int)res.StatusCode}: {Truncate(raw, 200)}");

            return ParseGeminiImageResponse(raw, model);
        }
        catch (Exception ex)
        {
            return Failed("Google Gemini", $"Erro ao gerar fundo contextual no Gemini: {ex.Message}");
        }
    }

    private async Task<AiEnhancementResult> GenerateContextBackgroundWithPhotoroomAsync(
        byte[] cutoutPngBytes,
        string fileName,
        string contextPrompt,
        bool addShadow,
        CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(cutoutPngBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(fileContent, "imageFile", Path.ChangeExtension(fileName, ".png"));
            form.Add(new StringContent("false"), "removeBackground");
            form.Add(new StringContent(contextPrompt), "background.prompt");
            if (addShadow)
                form.Add(new StringContent("ai.soft"), "shadow.mode");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.PhotoroomBaseUrl.TrimEnd('/')}/v2/edit")
            {
                Content = form
            };
            req.Headers.Add("x-api-key", _config.PhotoroomApiKey);

            using var res = await _httpClient.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync(ct);
                return Failed("Photoroom API v2", $"Photoroom retornou HTTP {(int)res.StatusCode}: {Truncate(err, 200)}");
            }

            var outBytes = await res.Content.ReadAsByteArrayAsync(ct);
            var (w, h) = GetDimensions(outBytes);
            return new AiEnhancementResult(
                Succeeded: true,
                OutputBytes: outBytes,
                ContentType: "image/png",
                FileExtension: ".png",
                Format: ImageFormat.Png,
                Width: w,
                Height: h,
                ProviderUsed: "BiRefNet Lite + Photoroom API v2 (AI Background)",
                IsDevFallback: false,
                Note: $"Recorte BiRefNet Lite composto sobre cenário IA Photoroom para \"{Truncate(contextPrompt, 90)}\".");
        }
        catch (Exception ex)
        {
            return Failed("Photoroom API v2", $"Erro ao gerar fundo no Photoroom: {ex.Message}");
        }
    }

    private static Image<Rgba32> BuildProceduralContextBackdrop(int width, int height, string contextPrompt)
    {
        var lower = contextPrompt.ToLowerInvariant();

        // Paletas fotográficas baseadas no contexto digitado (parede topo, parede base, superfície/mesa, foco de luz)
        (Rgba32 WallTop, Rgba32 WallMid, Rgba32 SurfaceTop, Rgba32 SurfaceBot, Rgba32 Glow) palette = lower switch
        {
            var s when s.Contains("mármore") || s.Contains("marmore") || s.Contains("marble") || s.Contains("cozinha") || s.Contains("kitchen")
                => (new Rgba32(236, 239, 244), new Rgba32(216, 222, 233), new Rgba32(246, 247, 249), new Rgba32(215, 220, 228), new Rgba32(255, 255, 255)),
            var s when s.Contains("madeira") || s.Contains("wood") || s.Contains("rústic") || s.Contains("rustic") || s.Contains("café") || s.Contains("cafe")
                => (new Rgba32(226, 214, 198), new Rgba32(190, 168, 142), new Rgba32(148, 104, 68), new Rgba32(96, 62, 38), new Rgba32(255, 240, 214)),
            var s when s.Contains("praia") || s.Contains("beach") || s.Contains("verão") || s.Contains("verao") || s.Contains("mar") || s.Contains("sol")
                => (new Rgba32(92, 178, 235), new Rgba32(175, 224, 248), new Rgba32(242, 222, 182), new Rgba32(214, 184, 134), new Rgba32(255, 244, 200)),
            var s when s.Contains("floresta") || s.Contains("nature") || s.Contains("botânic") || s.Contains("botanic") || s.Contains("verde") || s.Contains("plant")
                => (new Rgba32(42, 76, 56), new Rgba32(84, 128, 92), new Rgba32(118, 140, 102), new Rgba32(62, 84, 58), new Rgba32(220, 245, 210)),
            var s when s.Contains("escuro") || s.Contains("dark") || s.Contains("luxo") || s.Contains("luxury") || s.Contains("preto") || s.Contains("black")
                => (new Rgba32(18, 22, 34), new Rgba32(34, 40, 58), new Rgba32(28, 32, 46), new Rgba32(12, 14, 22), new Rgba32(110, 130, 190)),
            var s when s.Contains("neon") || s.Contains("cyber") || s.Contains("gamer") || s.Contains("roxo")
                => (new Rgba32(22, 12, 48), new Rgba32(64, 22, 110), new Rgba32(20, 26, 54), new Rgba32(10, 12, 28), new Rgba32(0, 220, 255)),
            var s when s.Contains("natal") || s.Contains("christmas") || s.Contains("vermelho")
                => (new Rgba32(110, 20, 28), new Rgba32(160, 36, 42), new Rgba32(235, 228, 218), new Rgba32(198, 186, 172), new Rgba32(255, 225, 165)),
            _ => (new Rgba32(230, 236, 248), new Rgba32(204, 214, 234), new Rgba32(244, 246, 251), new Rgba32(214, 222, 236), new Rgba32(255, 255, 255))
        };

        var img = new Image<Rgba32>(width, height);
        var horizonY = (int)(height * 0.68);
        var lightX = width * 0.5f;
        var lightY = height * 0.34f;
        var maxDist = MathF.Sqrt(width * width + height * height) * 0.6f;

        img.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < height; y++)
            {
                var row = accessor.GetRowSpan(y);
                var isSurface = y >= horizonY;
                var t = isSurface
                    ? (float)(y - horizonY) / Math.Max(1, height - horizonY)
                    : (float)y / Math.Max(1, horizonY);

                var baseR = isSurface ? Lerp(palette.SurfaceTop.R, palette.SurfaceBot.R, t) : Lerp(palette.WallTop.R, palette.WallMid.R, t);
                var baseG = isSurface ? Lerp(palette.SurfaceTop.G, palette.SurfaceBot.G, t) : Lerp(palette.WallTop.G, palette.WallMid.G, t);
                var baseB = isSurface ? Lerp(palette.SurfaceTop.B, palette.SurfaceBot.B, t) : Lerp(palette.WallTop.B, palette.WallMid.B, t);

                for (var x = 0; x < width; x++)
                {
                    var dx = x - lightX;
                    var dy = y - lightY;
                    var dist = MathF.Sqrt(dx * dx + dy * dy);
                    var glowStrength = Math.Clamp(1f - (dist / maxDist), 0f, 1f) * 0.24f;

                    var r = (byte)Math.Clamp(baseR + (palette.Glow.R - baseR) * glowStrength, 0, 255);
                    var g = (byte)Math.Clamp(baseG + (palette.Glow.G - baseG) * glowStrength, 0, 255);
                    var b = (byte)Math.Clamp(baseB + (palette.Glow.B - baseB) * glowStrength, 0, 255);
                    row[x] = new Rgba32(r, g, b, 255);
                }
            }
        });

        return img;
    }

    private static void DrawSoftContactShadow(Image<Rgba32> canvas, Image<Rgba32> foreground)
    {
        // Localiza a bounding box do objeto recortado (pixels com Alpha > 40)
        int minX = foreground.Width, maxX = 0, maxY = 0;
        for (var y = 0; y < foreground.Height; y++)
        {
            for (var x = 0; x < foreground.Width; x++)
            {
                if (foreground[x, y].A > 40)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX <= minX || maxY <= 0) return;

        var cx = (minX + maxX) / 2f;
        var cy = Math.Min(canvas.Height - 4, maxY + 2);
        var rx = Math.Max(12f, (maxX - minX) * 0.46f);
        var ry = Math.Max(6f, rx * 0.14f);

        var startY = Math.Max(0, (int)(cy - ry * 1.4f));
        var endY = Math.Min(canvas.Height - 1, (int)(cy + ry * 1.4f));
        var startX = Math.Max(0, (int)(cx - rx * 1.4f));
        var endX = Math.Min(canvas.Width - 1, (int)(cx + rx * 1.4f));

        for (var y = startY; y <= endY; y++)
        {
            for (var x = startX; x <= endX; x++)
            {
                var nx = (x - cx) / rx;
                var ny = (y - cy) / ry;
                var d = nx * nx + ny * ny;
                if (d < 1.3f)
                {
                    var alpha = Math.Clamp((1f - (d / 1.3f)) * 0.38f, 0f, 0.38f);
                    var px = canvas[x, y];
                    canvas[x, y] = new Rgba32(
                        (byte)(px.R * (1f - alpha)),
                        (byte)(px.G * (1f - alpha)),
                        (byte)(px.B * (1f - alpha)),
                        px.A);
                }
            }
        }
    }

    private static float Lerp(byte a, byte b, float t) => a + (b - a) * t;

    private static AiEnhancementResult Failed(string provider, string message) =>
        new(false, null, "application/json", "", ImageFormat.Png, 0, 0, provider, false, null, message);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
