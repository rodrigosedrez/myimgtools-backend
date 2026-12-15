using System.Net;
using System.Text;
using System.Text.Json;
using Aplication.DTOs.Common;
using Aplication.DTOs.PlatformPresets;
using Domain.Enums;
using Microsoft.Extensions.Options;
using Moq;
using PresetsCatalogApi.Models;
using PresetsCatalogApi.Services;

namespace MyImgTools.UnitTests.PresetsCatalogApi;

public class AiCatalogTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    [Fact]
    public void PortalRegistry_ShouldSeedDefaultsAndSupportCrud()
    {
        var registry = new PortalRegistry();
        var initial = registry.GetAll();

        Assert.Equal(6, initial.Count);

        var added = registry.Add(new CreatePortalRequest(
            "TikTok Shop Brasil",
            EcommercePlatform.Custom,
            "https://seller-br.tiktok.com",
            "Capa 1:1 e thumbnail de vídeo"));

        Assert.Equal("TikTok Shop Brasil", added.Name);
        Assert.True(added.Enabled);
        Assert.Equal(7, registry.GetAll().Count);

        var toggled = registry.Toggle(added.Id);
        Assert.False(toggled?.Enabled);

        Assert.True(registry.Remove(added.Id));
        Assert.Null(registry.GetById(added.Id));
    }

    [Fact]
    public async Task GeminiCollector_WithoutApiKey_ShouldUseMultiTypeFallbackCatalog()
    {
        var config = new AiRuntimeConfig(Options.Create(new AiCollectorOptions { ApiKey = "" }));
        var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Não deveria chamar HTTP externo sem API key."));
        var collector = new GeminiAiPresetCollector(new HttpClient(handler), config);

        var portal = new EcommercePortalTarget { Name = "Mercado Livre", Platform = EcommercePlatform.MercadoLivre };
        var result = await collector.CollectForPortalAsync(portal);

        Assert.True(result.Succeeded);
        Assert.Equal(5, result.Presets.Count);
        Assert.Contains(result.Presets, p => p.ImageType == PresetImageType.ProductMain);
        Assert.Contains(result.Presets, p => p.ImageType == PresetImageType.StoreBanner);
        Assert.Contains(result.Presets, p => p.ImageType == PresetImageType.VideoCover);
    }

    [Fact]
    public async Task GeminiCollector_WithValidGroundedResponse_ShouldParsePresetsAndSources()
    {
        var geminiJson = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  {
                    "text": "```json\n[{\"name\":\"TikTok Shop — Produto 1:1\",\"imageType\":\"ProductMain\",\"width\":1200,\"height\":1200,\"outputFormat\":\"WebP\",\"quality\":90,\"maxFileSizeBytes\":5000000,\"backgroundColorHex\":\"#FFFFFF\",\"summary\":\"Formato quadrado oficial\"},{\"name\":\"TikTok Shop — Banner Loja\",\"imageType\":\"StoreBanner\",\"width\":1920,\"height\":480,\"outputFormat\":\"Jpeg\",\"quality\":85,\"backgroundColorHex\":null,\"summary\":\"Banner horizontal de loja\"},{\"name\":\"TikTok Shop — Capa de Vídeo\",\"imageType\":\"VideoCover\",\"width\":1080,\"height\":1920,\"outputFormat\":\"WebP\",\"quality\":85,\"summary\":\"Capa vertical 9:16\"}]\n```"
                  }
                ]
              },
              "groundingMetadata": {
                "groundingChunks": [
                  { "web": { "uri": "https://seller-br.tiktok.com/docs/images" } }
                ]
              }
            }
          ]
        }
        """;

        var config = new AiRuntimeConfig(Options.Create(new AiCollectorOptions
        {
            ApiKey = "test-gemini-key",
            Model = "gemini-2.5-flash"
        }));

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(geminiJson, Encoding.UTF8, "application/json")
        });

        var collector = new GeminiAiPresetCollector(new HttpClient(handler), config);
        var portal = new EcommercePortalTarget { Name = "TikTok Shop", Platform = EcommercePlatform.Custom };

        var output = await collector.CollectForPortalAsync(portal);

        Assert.True(output.Succeeded);
        Assert.Equal(3, output.Presets.Count);
        Assert.Equal(PresetImageType.ProductMain, output.Presets[0].ImageType);
        Assert.Equal(PresetImageType.StoreBanner, output.Presets[1].ImageType);
        Assert.Equal(PresetImageType.VideoCover, output.Presets[2].ImageType);
        Assert.Equal("TikTok Shop — Produto 1:1", output.Presets[0].Name);
        Assert.Equal(1200, output.Presets[0].TargetDimensions.Width);
        Assert.Equal("https://seller-br.tiktok.com/docs/images", output.Presets[0].SourceUrl);
        Assert.Single(output.GroundingSources);
    }

    [Fact]
    public async Task MainApiClient_ShouldAuthenticateViaOAuthAndCacheToken()
    {
        var tokenCalls = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/oauth/token"))
            {
                tokenCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"jwt-token\",\"expires_in\":3600}", Encoding.UTF8, "application/json")
                };
            }

            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new AiCollectorOptions
        {
            MainApiBaseUrl = "http://mainapi:8080",
            OAuthClientId = "myimgtools-catalog",
            OAuthClientSecret = "secret"
        });

        var client = new MainApiClient(new HttpClient(handler), options);

        await client.GetPresetsAsync();
        await client.GetPresetsAsync();

        Assert.Equal(1, tokenCalls);
    }

    [Fact]
    public async Task AiCatalogOrchestrator_ShouldGenerateDeduplicatedProposalsAndPublishOnApprove()
    {
        var registry = new PortalRegistry();
        var customPortal = registry.Add(new CreatePortalRequest("Shein Brasil", EcommercePlatform.Custom));

        var aiCollector = new Mock<IAiPresetCollector>();
        aiCollector.Setup(c => c.CollectForPortalAsync(customPortal, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiPortalCollectionOutput(
                Succeeded: true,
                Presets:
                [
                    new AiDiscoveredPreset(
                        "Shein — Capa Produto",
                        EcommercePlatform.Custom,
                        PresetImageType.ProductMain,
                        new DimensionsDto(1340, 1785),
                        ImageFormat.Jpeg,
                        90,
                        3_000_000,
                        "#FFFFFF",
                        "https://seller.shein.com/images",
                        "Proporção 3:4 recomendada pela Shein")
                ],
                GroundingSources: ["https://seller.shein.com/images"]));

        var publishedId = Guid.NewGuid();
        var mainApi = new Mock<IMainApiClient>();
        mainApi.Setup(m => m.GetPresetsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        mainApi.Setup(m => m.CreateSystemPresetAsync(It.IsAny<CreatePlatformPresetRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPresetResponse(
                publishedId, "Shein — Capa Produto", EcommercePlatform.Custom, "Shein Brasil", "https://seller.shein.com/images", PresetImageType.ProductMain, new DimensionsDto(1340, 1785, 1340d / 1785d),
                ImageFormat.Jpeg, 90, 3_000_000, "#FFFFFF", "Proporção 3:4 recomendada pela Shein", "https://seller.shein.com/images", "Proporção 3:4 recomendada pela Shein (1340x1785 px · Jpeg · Qualidade 90% · Máx 3 MB · Fundo #FFFFFF)", true, null, DateTime.UtcNow, null));

        var store = new ProposalStore();
        var config = new AiRuntimeConfig(Options.Create(new AiCollectorOptions { ApiKey = "key" }));
        var orchestrator = new AiCatalogOrchestrator(registry, aiCollector.Object, mainApi.Object, store, config);

        var firstRun = await orchestrator.AnalyzeAsync(customPortal.Id, autoPublish: true);
        Assert.Equal(1, firstRun.PortalsAnalyzed);
        Assert.Equal(1, firstRun.NewProposalsCreated);
        Assert.NotNull(store.LastReport);

        var approved = store.GetAll(ProposalStatus.Approved).Single();
        Assert.Equal(ProposalStatus.Approved, approved.Status);
        Assert.Equal(publishedId, approved.PublishedPresetId);
        mainApi.Verify(m => m.CreateSystemPresetAsync(
            It.Is<CreatePlatformPresetRequest>(r => r.Name == "Shein — Capa Produto" && r.IsSystemDefault),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
