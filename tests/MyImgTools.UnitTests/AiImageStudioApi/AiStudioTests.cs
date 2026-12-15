using System.Net;
using System.Text;
using AiImageStudioApi.Models;
using AiImageStudioApi.Services;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MyImgTools.UnitTests.AiImageStudioApi;

public class AiStudioTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_responder(request));
    }

    private static byte[] SamplePng(int w = 120, int h = 100)
    {
        using var img = new Image<Rgba32>(w, h, Color.MediumPurple);
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Fact]
    public void RuntimeConfig_ShouldUpdateKeysSafely()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions()));
        Assert.False(cfg.PhotoroomConfigured);
        Assert.False(cfg.FalAiConfigured);
        Assert.False(cfg.GeminiConfigured);

        cfg.Update(new UpdateAiProvidersConfigRequest("pr-key", "fal-key", "gem-key", "gemini-2.5-flash-image"));

        Assert.True(cfg.PhotoroomConfigured);
        Assert.True(cfg.FalAiConfigured);
        Assert.True(cfg.GeminiConfigured);
    }

    [Fact]
    public async Task RemoveBackgroundAsync_WithoutKey_ShouldRespectAllowDevFallbackFlag()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions()));
        var svc = new AiImageEnhancerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), cfg);
        var src = SamplePng(100, 100);

        var blocked = await svc.RemoveBackgroundAsync(src, "p.png", "#FFFFFF", true, allowDevFallback: false);
        Assert.False(blocked.Succeeded);

        var simulated = await svc.RemoveBackgroundAsync(src, "p.png", "#FFFFFF", true, allowDevFallback: true);
        Assert.True(simulated.Succeeded);
        Assert.True(simulated.IsDevFallback);
        Assert.True(simulated.OutputBytes?.Length > 0);
    }

    private static byte[] SampleProductOnWhiteBgPng(int w = 120, int h = 100)
    {
        using var img = new Image<Rgba32>(w, h, Color.White);
        for (var y = 30; y < 70; y++)
            for (var x = 40; x < 80; x++)
                img[x, y] = new Rgba32(220, 40, 40, 255);
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task RemoveBackgroundAsync_WithoutBackgroundColor_ShouldProduceTrueTransparentPng()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions()));
        var svc = new AiImageEnhancerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), cfg);
        var src = SampleProductOnWhiteBgPng(120, 100);

        var result = await svc.RemoveBackgroundAsync(src, "logo.png", backgroundColorHex: null, addStudioShadow: false, allowDevFallback: true, tolerance: 38);

        Assert.True(result.Succeeded);
        Assert.Equal("image/png", result.ContentType);
        Assert.NotNull(result.OutputBytes);

        using var outImg = Image.Load<Rgba32>(result.OutputBytes!);
        Assert.Equal(0, outImg[0, 0].A);
        Assert.Equal(0, outImg[119, 99].A);
        Assert.Equal(255, outImg[60, 50].A);
    }

    [Fact]
    public async Task CreateThumbnailAsync_MergingBaseAndOverlayWithTransparentBg_ShouldProduceExactDimensions()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions()));
        var svc = new AiImageEnhancerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), cfg);
        var baseImg = SamplePng(640, 480);
        var overlayImg = SampleProductOnWhiteBgPng(200, 200);

        var result = await svc.CreateThumbnailAsync(
            baseImg,
            overlayImg,
            "product.png",
            removeOverlayBackground: true,
            width: 1280,
            height: 720,
            outputFormat: global::Domain.Enums.ImageFormat.WebP,
            overlayPosition: "Right",
            overlayScalePercent: 65,
            tolerance: 38,
            allowDevFallback: true);

        Assert.True(result.Succeeded);
        Assert.Equal(1280, result.Width);
        Assert.Equal(720, result.Height);
        Assert.Equal("image/webp", result.ContentType);
        Assert.True(result.OutputBytes?.Length > 0);
    }

    [Fact]
    public async Task RemoveBackgroundAsync_WithLocalNeuralEngineConfigured_ShouldUseHybridNeuralProvider()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions
        {
            LocalNeuralEngineUrl = "http://aineuralengine:5000",
            LocalNeuralDefaultModel = "birefnet-general-lite"
        }));

        var neuralPng = SamplePng(100, 100);
        var handler = new StubHandler(req =>
        {
            Assert.Equal("http://aineuralengine:5000/remove", req.RequestUri?.ToString());
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(neuralPng)
            };
            resp.Headers.Add("X-Neural-Model", "birefnet-general-lite");
            return resp;
        });

        var svc = new AiImageEnhancerService(new HttpClient(handler), cfg);
        var result = await svc.RemoveBackgroundAsync(SampleProductOnWhiteBgPng(100, 100), "item.png", null, false, allowDevFallback: false);

        Assert.True(result.Succeeded);
        Assert.False(result.IsDevFallback);
        Assert.Contains("birefnet-general-lite", result.ProviderUsed);
        Assert.Equal("image/png", result.ContentType);
    }

    [Fact]
    public async Task GenerateContextualBackgroundAsync_ShouldCutoutWithBiRefNetAndComposeOntoContextScene()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions
        {
            LocalNeuralEngineUrl = "http://aineuralengine:5000",
            LocalNeuralDefaultModel = "birefnet-general-lite"
        }));

        // Simula retorno translúcido do BiRefNet Lite (objeto vermelho no centro, bordas Alpha=0)
        using var cutoutImg = new Image<Rgba32>(120, 100, Color.Transparent);
        for (var y = 30; y < 70; y++)
            for (var x = 40; x < 80; x++)
                cutoutImg[x, y] = new Rgba32(220, 40, 40, 255);
        using var cutMs = new MemoryStream();
        cutoutImg.SaveAsPng(cutMs);
        var cutoutBytes = cutMs.ToArray();

        var handler = new StubHandler(req =>
        {
            Assert.Equal("http://aineuralengine:5000/remove", req.RequestUri?.ToString());
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(cutoutBytes) };
            resp.Headers.Add("X-Neural-Model", "birefnet-general-lite");
            return resp;
        });

        var svc = new AiImageEnhancerService(new HttpClient(handler), cfg);
        var result = await svc.GenerateContextualBackgroundAsync(
            SampleProductOnWhiteBgPng(120, 100),
            "produto.png",
            contextPrompt: "Estúdio escuro minimalista de luxo",
            neuralModel: "birefnet-general-lite",
            addShadow: true,
            allowDevFallback: true);

        Assert.True(result.Succeeded);
        Assert.Equal("image/png", result.ContentType);
        Assert.Contains("birefnet-general-lite", result.ProviderUsed);
        Assert.NotNull(result.OutputBytes);

        using var outImg = Image.Load<Rgba32>(result.OutputBytes!);
        // Fundo escuro gerado (opaco, não mais transparente nem branco) e produto vermelho preservado no centro
        Assert.Equal(255, outImg[0, 0].A);
        Assert.True(outImg[0, 0].R < 80);
        Assert.True(outImg[60, 50].R > 180);
    }

    [Fact]
    public async Task UpscaleAsync_WithDevFallback_ShouldDoubleDimensions()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions()));
        var svc = new AiImageEnhancerService(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), cfg);
        var src = SamplePng(100, 80);

        var result = await svc.UpscaleAsync(src, "image/png", scaleFactor: 2, allowDevFallback: true);

        Assert.True(result.Succeeded);
        Assert.Equal(200, result.Width);
        Assert.Equal(160, result.Height);
    }

    [Fact]
    public void ParseGeminiImageResponse_ShouldDecodeInlineBase64Image()
    {
        var pngBase64 = Convert.ToBase64String(SamplePng(64, 64));
        var json = $$"""
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  { "text": "Fundo branco aplicado" },
                  { "inlineData": { "mimeType": "image/png", "data": "{{pngBase64}}" } }
                ]
              }
            }
          ]
        }
        """;

        var result = AiImageEnhancerService.ParseGeminiImageResponse(json, "gemini-2.5-flash-image");

        Assert.True(result.Succeeded);
        Assert.False(result.IsDevFallback);
        Assert.Equal(64, result.Width);
        Assert.Equal(64, result.Height);
        Assert.Equal("Fundo branco aplicado", result.Note);
    }

    [Fact]
    public void ThumbnailLayerPlanner_ShouldFactorExplosionCharactersAndTextIntoSeparateEditableLayers()
    {
        var prompt = "Quero uma thumbnail com uma explosão ao fundo com messi e CR7 segurando cada um uma pizza e com o texto na frente - agora vai";
        var factored = ThumbnailLayerPlannerService.DecomposePromptLocally(prompt);

        Assert.Equal("explosion", factored.ThemeMood);
        Assert.Contains("explosão", factored.BackgroundPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.True(factored.Subjects.Count >= 1);
        Assert.Contains(factored.Subjects, s => s.Prompt.Contains("messi", StringComparison.OrdinalIgnoreCase));
        Assert.Single(factored.Texts);
        Assert.Equal("AGORA VAI", factored.Texts[0].Text);

        var bgBytes = ThumbnailLayerPlannerService.RenderProceduralBackground(320, 180, factored.ThemeMood, factored.PrimaryColor, factored.SecondaryColor);
        Assert.NotEmpty(bgBytes);
    }

    [Fact]
    public async Task CloudflareWorkersAiImageService_ShouldCallFlux1SchnellEndpointAndDecodeBase64()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions
        {
            CloudflareAiAccountId = "acc_123",
            CloudflareAiApiToken = "cf_tok_test",
            CloudflareAiImageModel = "@cf/black-forest-labs/flux-1-schnell"
        }));

        var sampleB64 = Convert.ToBase64String(SamplePng(64, 64));
        var handler = new StubHandler(req =>
        {
            Assert.Equal("https://api.cloudflare.com/client/v4/accounts/acc_123/ai/run/@cf/black-forest-labs/flux-1-schnell", req.RequestUri?.ToString());
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("cf_tok_test", req.Headers.Authorization?.Parameter);
            var json = $$"""{"result":{"image":"{{sampleB64}}"},"success":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var svc = new CloudflareWorkersAiImageService(new HttpClient(handler), cfg);
        var res = await svc.GenerateImageAsync("Explosão cinematográfica ao fundo", steps: 4);

        Assert.True(res.Succeeded);
        Assert.NotNull(res.ImageBytes);
        Assert.Equal("image/png", res.ContentType);
        Assert.Contains("flux-1-schnell", res.ProviderLabel);
    }

    [Fact]
    public async Task CloudflareWorkersAiImageService_ShouldPrioritizeCustomWorkerUrlWhenConfigured()
    {
        var cfg = new AiStudioRuntimeConfig(Options.Create(new AiStudioOptions
        {
            CloudflareAiWorkerUrl = "https://sample-ai-worker.example.workers.dev/",
            CloudflareAiWorkerApiKey = "worker_secret_key",
            CloudflareAiImageModel = "@cf/black-forest-labs/flux-1-schnell"
        }));

        Assert.True(cfg.CloudflareWorkerConfigured);
        Assert.True(cfg.CloudflareAiConfigured);

        var sampleB64 = Convert.ToBase64String(SamplePng(64, 64));
        var handler = new StubHandler(req =>
        {
            Assert.Equal("https://sample-ai-worker.example.workers.dev/", req.RequestUri?.ToString());
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("worker_secret_key", req.Headers.Authorization?.Parameter);
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                success = true,
                model = "@cf/black-forest-labs/flux-1-schnell",
                result = new { image = sampleB64 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var svc = new CloudflareWorkersAiImageService(new HttpClient(handler), cfg);
        var res = await svc.GenerateImageAsync("Messi segurando uma pizza", steps: 4);

        Assert.True(res.Succeeded);
        Assert.NotNull(res.ImageBytes);
        Assert.Contains("Cloudflare Worker AI", res.ProviderLabel);
    }
}
