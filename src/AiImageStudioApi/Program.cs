using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using AiImageStudioApi.Models;
using AiImageStudioApi.Services;
using Aplication.Storage;
using Domain.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.Configure<AiStudioOptions>(builder.Configuration.GetSection(AiStudioOptions.SectionName));
builder.Services.Configure<JwtValidationOptions>(builder.Configuration.GetSection(JwtValidationOptions.SectionName));

var r2Options = builder.Configuration.GetSection(CloudflareR2Options.SectionName).Get<CloudflareR2Options>()
    ?? new CloudflareR2Options();
var studioOptions = builder.Configuration.GetSection(AiStudioOptions.SectionName).Get<AiStudioOptions>()
    ?? new AiStudioOptions();
if (string.IsNullOrWhiteSpace(r2Options.LocalFallbackPath))
    r2Options.LocalFallbackPath = studioOptions.StoragePath;

builder.Services.AddSingleton(r2Options);
builder.Services.AddHttpClient<IObjectStorageService, CloudflareR2StorageService>();
builder.Services.AddSingleton<IAiStudioRuntimeConfig, AiStudioRuntimeConfig>();
builder.Services.AddSingleton<IAiLocalStorage, AiLocalStorage>();
builder.Services.AddSingleton<IAiFfmpegHelper, AiFfmpegHelper>();
builder.Services.AddHttpClient<ICloudflareWorkersAiImageService, CloudflareWorkersAiImageService>();
builder.Services.AddHttpClient<IAiImageEnhancerService, AiImageEnhancerService>();
builder.Services.AddHttpClient<IThumbnailLayerPlannerService, ThumbnailLayerPlannerService>();
builder.Services.AddHttpClient("StockGalleryHealth");
builder.Services.AddSingleton<StockGalleryHealthMonitor>();
builder.Services.AddSingleton<IStockGalleryHealthMonitor>(sp => sp.GetRequiredService<StockGalleryHealthMonitor>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<StockGalleryHealthMonitor>());
builder.Services.AddHttpClient<IFlyerLayerPlannerService, FlyerLayerPlannerService>();
builder.Services.AddHttpClient<IStockMediaGalleryService, StockMediaGalleryService>();
builder.Services.AddHttpClient<ISocialMediaStudioService, SocialMediaStudioService>();
builder.Services.AddHttpClient<IMainApiMetadataSync, MainApiMetadataSync>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        if (studioOptions.AllowedCorsOrigins.Contains("*"))
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        else
            policy.WithOrigins(studioOptions.AllowedCorsOrigins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
    });
});

// Proteção OAuth 2.0 Bearer (JWT) idêntica à MainApi e demais Minimal APIs
var jwtOptions = builder.Configuration.GetSection(JwtValidationOptions.SectionName).Get<JwtValidationOptions>()
    ?? throw new InvalidOperationException("A seção 'OAuth2' não foi configurada.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SecretKey))
        };
    });

builder.Services.AddAuthorization(options =>
{
    foreach (var scope in new[] { "media.read", "media.write" })
    {
        options.AddPolicy(scope, policy =>
            policy.RequireAuthenticatedUser()
                  .RequireAssertion(ctx =>
                      ctx.User.HasClaim("scp", scope) ||
                      ctx.User.HasClaim("http://schemas.microsoft.com/identity/claims/scope", scope) ||
                      ctx.User.FindAll("scope").Any(c =>
                          c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                 .Contains(scope, StringComparer.OrdinalIgnoreCase))));
    }
});

var startedAtUtc = DateTime.UtcNow;
var app = builder.Build();

// Middleware de versionamento v1 (aceita /api/v1/... e mantém aliases legados sem quebra)
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        ctx.Response.Headers["X-Api-Version"] = "1.0";
        return Task.CompletedTask;
    });
    if (ctx.Request.Path.StartsWithSegments("/api/v1", out var remainder))
    {
        ctx.Request.Path = remainder.HasValue ? remainder : "/";
    }
    await next();
});

app.UseRouting();
app.UseCors("FrontendPolicy");
// Front-end estático desabilitado temporariamente para testes de segurança
// app.UseDefaultFiles();
// app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Health check público (/api/v1/health e /health)
app.MapGet("/health", async (IAiStudioRuntimeConfig cfg, IAiFfmpegHelper ffmpeg, IAiImageEnhancerService enhancer, IObjectStorageService objectStorage, CancellationToken ct) => Results.Ok(new
{
    service = "AiImageStudioApi",
    apiVersion = "v1",
    tier = "Hybrid AI Studio (Neural Local ONNX + Cloud Pro)",
    ffmpegAvailable = await ffmpeg.IsAvailableAsync(ct),
    storage = new
    {
        provider = objectStorage.ProviderName,
        bucket = objectStorage.BucketName,
        cloudflareR2Active = objectStorage.IsCloudflareR2Active
    },
    providers = new
    {
        localNeuralEngine = await enhancer.IsLocalNeuralEngineHealthyAsync(ct),
        localNeuralModel = cfg.LocalNeuralDefaultModel,
        cloudflareWorkersAi = cfg.CloudflareAiConfigured,
        cloudflareAiMode = cfg.CloudflareWorkerConfigured ? "CustomWorker" : "DirectRestApi",
        cloudflareAiModel = cfg.CloudflareAiImageModel,
        photoroom = cfg.PhotoroomConfigured,
        falAi = cfg.FalAiConfigured,
        gemini = cfg.GeminiConfigured,
        geminiModel = cfg.GeminiImageModel
    },
    status = "Healthy",
    startedAtUtc,
    uptimeSeconds = Math.Round((DateTime.UtcNow - startedAtUtc).TotalSeconds, 1)
}));

// Proxy OAuth 2.0 para o front-end visual obter token na MainApi sem erro de CORS
app.MapPost("/auth/token", async (
    HttpRequest httpRequest,
    IHttpClientFactory httpClientFactory,
    IOptions<AiStudioOptions> options,
    CancellationToken ct) =>
{
    using var reader = new StreamReader(httpRequest.Body);
    var rawJson = await reader.ReadToEndAsync(ct);

    var client = httpClientFactory.CreateClient();
    var targetUrl = $"{options.Value.MainApiBaseUrl.TrimEnd('/')}/oauth/token";

    using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
    using var response = await client.PostAsync(targetUrl, content, ct);
    var responseBody = await response.Content.ReadAsStringAsync(ct);

    return Results.Content(responseBody, "application/json", Encoding.UTF8, (int)response.StatusCode);
});

var contentTypeProvider = new FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".webp"] = "image/webp";
contentTypeProvider.Mappings[".avif"] = "image/avif";

static bool IsAdminPrincipal(System.Security.Claims.ClaimsPrincipal user)
{
    if (user.IsInRole("Admin")
        || string.Equals(user.FindFirst("is_admin")?.Value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(user.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value, "Admin", StringComparison.OrdinalIgnoreCase))
        return true;

    return user.Claims.Any(c =>
        (c.Type == "scope" || c.Type == "scp")
        && c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("users.manage", StringComparer.OrdinalIgnoreCase));
}

static bool IsPaidOrAdminPrincipal(System.Security.Claims.ClaimsPrincipal user)
{
    if (IsAdminPrincipal(user)) return true;
    var planClaim = user.FindFirst("plan_tier")?.Value ?? user.FindFirst("plan")?.Value ?? "Free";
    return string.Equals(planClaim, "Paid", StringComparison.OrdinalIgnoreCase);
}

static bool IsSafeStorageKey(string? storageKey)
{
    if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Length > 512) return false;
    if (storageKey.Contains("..", StringComparison.Ordinal)
        || storageKey.Contains('\\', StringComparison.Ordinal)
        || storageKey.StartsWith('/')
        || storageKey.Any(c => char.IsControl(c)))
        return false;
    return true;
}

app.MapGet("/files/{*storageKey}", async (
    string storageKey,
    System.Security.Claims.ClaimsPrincipal user,
    IObjectStorageService objectStorage,
    CancellationToken ct) =>
{
    if (!IsSafeStorageKey(storageKey))
        return Results.BadRequest(new { message = "Chave de arquivo inválida." });

    // Isolamento de dono para chaves prefixadas com u/{ownerId}/
    if (storageKey.StartsWith("u/", StringComparison.OrdinalIgnoreCase) && !IsAdminPrincipal(user))
    {
        var sub = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst("sub")?.Value;
        var expectedPrefix = $"u/{sub}/";
        if (string.IsNullOrWhiteSpace(sub) || !storageKey.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            return Results.Forbid();
    }

    var file = await objectStorage.ReadAsync(storageKey, ct);
    if (file is null) return Results.NotFound();

    return Results.File(file.Value.Bytes, file.Value.ContentType);
}).RequireAuthorization("media.read");

var aiGroup = app.MapGroup("/ai");

// Status dos provedores de IA (nunca retorna chaves em texto puro)
aiGroup.MapGet("/providers", (IAiStudioRuntimeConfig cfg) => Results.Ok(new
{
    localNeuralRemoval = new { configured = cfg.LocalNeuralConfigured, model = cfg.LocalNeuralDefaultModel, feature = "Remoção de fundo local Alpha=0 (BiRefNet Lite ONNX — $0)" },
    cloudflareWorkersAi = new { configured = cfg.CloudflareAiConfigured, mode = cfg.CloudflareWorkerConfigured ? "CustomWorker" : "DirectRestApi", model = cfg.CloudflareAiImageModel, feature = "Geração de imagens rápida e barata (FLUX.1 [schnell] — 10k Neurons/dia grátis + ~$0.003/img)" },
    photoroom = new { configured = cfg.PhotoroomConfigured, feature = "Remoção de Fundo / Fundo Branco E-commerce (Sandbox 1.000/mês grátis)" },
    falAi = new { configured = cfg.FalAiConfigured, feature = "Upscaling IA 2x / 4x Real-ESRGAN (~$0.003/img)" },
    gemini = new { configured = cfg.GeminiConfigured, model = cfg.GeminiImageModel, feature = "Edição Generativa de Imagem por Prompt (Free Tier Dev)" }
})).RequireAuthorization("media.read");

// Configuração de chaves de API em tempo de execução (RESTRITO A ADMINISTRADORES)
aiGroup.MapPost("/config", (
    UpdateAiProvidersConfigRequest request,
    System.Security.Claims.ClaimsPrincipal user,
    IAiStudioRuntimeConfig cfg) =>
{
    if (!IsAdminPrincipal(user))
        return Results.Forbid();

    cfg.Update(request);
    return Results.Ok(new
    {
        photoroomConfigured = cfg.PhotoroomConfigured,
        falAiConfigured = cfg.FalAiConfigured,
        geminiConfigured = cfg.GeminiConfigured,
        geminiImageModel = cfg.GeminiImageModel
    });
}).RequireAuthorization("media.write");

// 1. Remoção de Fundo / Fundo Branco E-commerce (Photoroom API)
aiGroup.MapPost("/remove-background", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var bgHex = string.IsNullOrWhiteSpace(form["backgroundColorHex"]) ? null : form["backgroundColorHex"].ToString().Trim();
    var addShadow = bool.TryParse(form["addStudioShadow"], out var sh) && sh;
    var tolerance = int.TryParse(form["tolerance"], out var tol) ? tol : 38;
    var neuralModel = string.IsNullOrWhiteSpace(form["neuralModel"]) ? null : form["neuralModel"].ToString().Trim();
    var preferredBgProvider = req.Headers["X-Portal-Ai-BgRemoval"].FirstOrDefault();
    var allowFallback = !bool.TryParse(form["allowDevFallback"], out var fb) || fb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    return await ExecuteAiOperationAsync(
        "remove-background", file, allowFallback, syncMainApi, ExtractBearerToken(req),
        enhancer, storage, mainApi,
        bytes => enhancer.RemoveBackgroundAsync(bytes, file.FileName, bgHex, addShadow, allowFallback, tolerance, neuralModel, ct, preferredBgProvider),
        ct);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 1.1 Fotografia Comercial E-commerce IA (Modo 3: Bria Product Shot fal.ai / Photoroom v2 / Gemini / Estúdio Branco 84%)
aiGroup.MapPost("/ecommerce-product-shot", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var scenePreset = string.IsNullOrWhiteSpace(form["scenePreset"]) ? "marble_luxury" : form["scenePreset"].ToString().Trim();
    var scenePrompt = string.IsNullOrWhiteSpace(form["scenePrompt"]) ? null : form["scenePrompt"].ToString().Trim();
    var width = int.TryParse(form["width"], out var w) && w > 0 ? w : 1080;
    var height = int.TryParse(form["height"], out var h) && h > 0 ? h : 1080;
    var preferredProvider = req.Headers["X-Portal-Ai-Ecommerce"].FirstOrDefault();
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    return await ExecuteAiOperationAsync(
        "ecommerce-product-shot", file, allowDevFallback: true, syncMainApi, ExtractBearerToken(req),
        enhancer, storage, mainApi,
        bytes => enhancer.GenerateEcommerceProductShotAsync(bytes, file.FileName, scenePreset, scenePrompt, width, height, preferredProvider, ct),
        ct);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 4. Geração de Thumbnail a partir de Vídeo, Imagem ou Mesclagem (Vídeo/Imagem + Overlay Translúcido)
aiGroup.MapPost("/thumbnail", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IAiFfmpegHelper ffmpeg,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie os arquivos via multipart/form-data." });

    var sw = Stopwatch.StartNew();
    var form = await req.ReadFormAsync(ct);

    var baseMedia = form.Files.GetFile("baseMedia") ?? form.Files.GetFile("file");
    if (baseMedia is null || baseMedia.Length == 0)
        return Results.BadRequest(new { message = "O arquivo 'baseMedia' (vídeo ou imagem) é obrigatório." });

    var overlayFile = form.Files.GetFile("overlayImage");
    var removeOverlayBg = !bool.TryParse(form["removeOverlayBackground"], out var rmBg) || rmBg;
    var width = int.TryParse(form["width"], out var w) && w > 0 ? w : 1280;
    var height = int.TryParse(form["height"], out var h) && h > 0 ? h : 720;
    var format = Enum.TryParse<ImageFormat>(form["outputFormat"], true, out var fmt) ? fmt : ImageFormat.WebP;
    var position = string.IsNullOrWhiteSpace(form["overlayPosition"]) ? "Right" : form["overlayPosition"].ToString().Trim();
    var scalePct = int.TryParse(form["overlayScalePercent"], out var sc) ? sc : 65;
    var tolerance = int.TryParse(form["tolerance"], out var tol) ? tol : 38;
    var neuralModel = string.IsNullOrWhiteSpace(form["neuralModel"]) ? null : form["neuralModel"].ToString().Trim();
    var videoTs = double.TryParse(form["videoTimestampSeconds"], NumberStyles.Any, CultureInfo.InvariantCulture, out var ts) ? ts : 1.0;
    var allowFallback = !bool.TryParse(form["allowDevFallback"], out var fb) || fb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    var isVideo = IsVideoFile(baseMedia);
    byte[] baseImageBytes;

    if (isVideo)
    {
        var tempVideo = Path.Combine(Path.GetTempPath(), $"ai_vid_{Guid.NewGuid():N}{Path.GetExtension(baseMedia.FileName)}");
        try
        {
            await using (var fs = File.Create(tempVideo))
                await baseMedia.CopyToAsync(fs, ct);

            baseImageBytes = await ffmpeg.ExtractFrameAsync(tempVideo, videoTs, ct);
        }
        finally
        {
            if (File.Exists(tempVideo)) File.Delete(tempVideo);
        }
    }
    else
    {
        using var ms = new MemoryStream();
        await baseMedia.CopyToAsync(ms, ct);
        baseImageBytes = ms.ToArray();
    }

    byte[]? overlayBytes = null;
    if (overlayFile is { Length: > 0 })
    {
        using var oms = new MemoryStream();
        await overlayFile.CopyToAsync(oms, ct);
        overlayBytes = oms.ToArray();
    }

    var preferredBgProvider = req.Headers["X-Portal-Ai-BgRemoval"].FirstOrDefault();
    var (srcW, srcH) = enhancer.GetDimensions(baseImageBytes);
    var result = await enhancer.CreateThumbnailAsync(
        baseImageBytes, overlayBytes, overlayFile?.FileName, removeOverlayBg,
        width, height, format, position, scalePct, tolerance, allowFallback, neuralModel, ct, preferredBgProvider);

    if (!result.Succeeded || result.OutputBytes is null)
        return Results.BadRequest(new { provider = result.ProviderUsed, message = result.ErrorMessage ?? "Falha ao gerar thumbnail." });

    var sourceStored = await storage.SaveAsync("ai/sources", $"thumb_src_{Path.GetFileNameWithoutExtension(baseMedia.FileName)}.png", baseImageBytes, "image/png", ct);
    var sourceKey = sourceStored.StorageKey;
    var outFileName = $"{Path.GetFileNameWithoutExtension(baseMedia.FileName)}_thumbnail_{result.Width}x{result.Height}{result.FileExtension}";
    var outStored = await storage.SaveAsync("ai/thumbnails", outFileName, result.OutputBytes, result.ContentType, ct);
    var outKey = outStored.StorageKey;

    Guid? assetId = null;
    Guid? jobId = null;
    Guid? processedId = null;
    string? syncWarning = null;

    var bearerToken = ExtractBearerToken(req);
    if (syncMainApi && !string.IsNullOrWhiteSpace(bearerToken))
    {
        (assetId, jobId, processedId, syncWarning) = await mainApi.RecordAiResultAsync(
            bearerToken, baseMedia.FileName, sourceKey, baseMedia.ContentType ?? "application/octet-stream",
            baseMedia.Length, srcW, srcH, outFileName, outKey, result.Format, result.Width, result.Height,
            result.OutputBytes.Length, isThumbnail: true, sourceMediaType: isVideo ? MediaType.Video : MediaType.Image, ct);
    }

    sw.Stop();

    return Results.Ok(new AiOperationResponse(
        Operation: overlayBytes is not null ? "thumbnail-merge" : (isVideo ? "thumbnail-video" : "thumbnail-image"),
        OriginalFileName: baseMedia.FileName,
        OriginalSizeBytes: baseMedia.Length,
        SourceWidth: srcW,
        SourceHeight: srcH,
        OutputFileName: outFileName,
        StorageKey: outKey,
        DownloadUrl: $"/api/v1/files/{outKey}",
        ContentType: result.ContentType,
        Format: result.Format,
        OutputWidth: result.Width,
        OutputHeight: result.Height,
        OutputSizeBytes: result.OutputBytes.Length,
        ProviderUsed: result.ProviderUsed,
        IsDevFallback: result.IsDevFallback,
        ElapsedMs: sw.ElapsedMilliseconds,
        MainApiMediaAssetId: assetId,
        MainApiJobId: jobId,
        MainApiProcessedImageId: processedId,
        SyncedWithMainApi: assetId.HasValue && jobId.HasValue && syncWarning is null,
        Note: result.Note,
        MainApiSyncWarning: syncWarning));
}).RequireAuthorization("media.write").DisableAntiforgery();

// 2. Upscaling IA 2x / 4x (fal.ai Real-ESRGAN)
aiGroup.MapPost("/upscale", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var scale = int.TryParse(form["scale"], out var sc) && sc == 4 ? 4 : 2;
    var allowFallback = !bool.TryParse(form["allowDevFallback"], out var fb) || fb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    return await ExecuteAiOperationAsync(
        $"upscale-{scale}x", file, allowFallback, syncMainApi, ExtractBearerToken(req),
        enhancer, storage, mainApi,
        bytes => enhancer.UpscaleAsync(bytes, file.ContentType ?? "image/png", scale, allowFallback, ct),
        ct);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 3. Edição Generativa por Prompt (Google Gemini API)
aiGroup.MapPost("/edit-prompt", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var prompt = form["prompt"].ToString().Trim();
    if (string.IsNullOrWhiteSpace(prompt))
        return Results.BadRequest(new { message = "O campo 'prompt' é obrigatório." });

    var allowFallback = !bool.TryParse(form["allowDevFallback"], out var fb) || fb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    return await ExecuteAiOperationAsync(
        "edit-prompt", file, allowFallback, syncMainApi, ExtractBearerToken(req),
        enhancer, storage, mainApi,
        bytes => enhancer.EditWithPromptAsync(bytes, file.ContentType ?? "image/png", prompt, allowFallback, ct),
        ct);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 5. Cenário Contextual IA: Recorta com BiRefNet Lite + Gera Fundo conforme Contexto
aiGroup.MapPost("/contextual-background", async (
    HttpRequest req,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var contextPrompt = form["contextPrompt"].ToString().Trim();
    if (string.IsNullOrWhiteSpace(contextPrompt))
        return Results.BadRequest(new { message = "Informe o campo 'contextPrompt' com o contexto desejado para o fundo." });

    var preferredBg = req.Headers["X-Portal-Ai-BgRemoval"].FirstOrDefault()?.Trim().ToLowerInvariant();
    var mappedNeural = preferredBg switch
    {
        "birefnet-local" => "birefnet-general-lite",
        "u2net-local" => "u2net",
        "silueta-local" => "silueta",
        "u2netp-local" => "u2netp",
        _ => "isnet-general-use"
    };
    var neuralModel = string.IsNullOrWhiteSpace(form["neuralModel"]) ? mappedNeural : form["neuralModel"].ToString().Trim();
    var addShadow = !bool.TryParse(form["addShadow"], out var sh) || sh;
    var allowFallback = !bool.TryParse(form["allowDevFallback"], out var fb) || fb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var sm) || sm;

    return await ExecuteAiOperationAsync(
        "contextual-background", file, allowFallback, syncMainApi, ExtractBearerToken(req),
        enhancer, storage, mainApi,
        bytes => enhancer.GenerateContextualBackgroundAsync(bytes, file.FileName, contextPrompt, neuralModel, addShadow, allowFallback, ct),
        ct);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 6. Planejador IA de Thumbnail em Camadas Editáveis (Fundo + Personagens + Texto estilo Reels)
aiGroup.MapPost("/thumbnail-plan", async (
    ThumbnailPlanRequest request,
    IThumbnailLayerPlannerService planner,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Prompt))
        return Results.BadRequest(new { message = "Informe o campo 'prompt' descrevendo a thumbnail desejada." });

    var plan = await planner.PlanAndGenerateLayersAsync(request, ct);
    return Results.Ok(plan);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 7. Geração / Pesquisa direta de imagem por IA para camada de Fundo ou Personagem (+ recorte neural opcional)
aiGroup.MapPost("/generate-layer", async (
    HttpRequest httpRequest,
    GenerateLayerImageRequest request,
    System.Security.Claims.ClaimsPrincipal user,
    IThumbnailLayerPlannerService planner,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Prompt))
        return Results.BadRequest(new { message = "Informe o campo 'prompt' com a cena ou objeto desejado." });

    var planClaim = user.FindFirst("plan_tier")?.Value ?? user.FindFirst("plan")?.Value ?? "Free";
    var isPaidOrAdmin = string.Equals(planClaim, "Paid", StringComparison.OrdinalIgnoreCase)
        || user.IsInRole("Admin")
        || string.Equals(user.FindFirst("is_admin")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    // Respeita a IA configurada pelo Administrador em Configurações -> IAs do Sistema
    var adminImageAi = httpRequest.Headers["X-Portal-Ai-Image"].FirstOrDefault()?.Trim().ToLowerInvariant();
    var mappedAdminProvider = adminImageAi switch
    {
        "google-gemini-image" => "gemini",
        "cloudflare-flux" => "cloudflare-flux",
        "fal-flux-pro" => "fal-flux-pro",
        _ => request.ImageProvider
    };

    var effectiveRequest = isPaidOrAdmin
        ? request with { ImageProvider = mappedAdminProvider }
        : request with
        {
            QualityTier = "draft",
            ImageProvider = string.Equals(request.ImageProvider, "pollinations", StringComparison.OrdinalIgnoreCase)
                ? "pollinations"
                : "cloudflare-flux"
        };

    var generated = await planner.GenerateLayerImageAsync(effectiveRequest, ct);
    return Results.Ok(generated);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 8. Planejador Multi-IA de Flyers em Camadas Editáveis (GPT / Gemini / Cloudflare / fal.ai / Local)
aiGroup.MapPost("/flyer-plan", async (
    FlyerPlanRequest request,
    System.Security.Claims.ClaimsPrincipal user,
    IFlyerLayerPlannerService flyerPlanner,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Prompt))
        return Results.BadRequest(new { message = "Informe o campo 'prompt' descrevendo o flyer desejado." });

    var planClaim = user.FindFirst("plan_tier")?.Value ?? user.FindFirst("plan")?.Value ?? "Free";
    var isPaidOrAdmin = string.Equals(planClaim, "Paid", StringComparison.OrdinalIgnoreCase)
        || user.IsInRole("Admin")
        || string.Equals(user.FindFirst("is_admin")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    var reqProvider = (request.PlannerProvider ?? "openai").Trim().ToLowerInvariant();
    var isPaidOnlyProvider = reqProvider.StartsWith("fal-", StringComparison.OrdinalIgnoreCase)
        || reqProvider == "cloudflare-flux-hq";

    var effectiveRequest = (!isPaidOrAdmin && isPaidOnlyProvider)
        ? request with { PlannerProvider = "cloudflare-flux" }
        : request;

    var plan = await flyerPlanner.PlanFlyerAsync(effectiveRequest, ct);
    return Results.Ok(plan);
}).RequireAuthorization("media.write").DisableAntiforgery();

// 9. Galeria de Imagens Gratuitas (Pixabay) com monitor de saúde (checagem horária) + cache + importação
aiGroup.MapGet("/stock-gallery/status", (IStockGalleryHealthMonitor healthMonitor) =>
{
    var snap = healthMonitor.GetSnapshot();
    return Results.Ok(new
    {
        available = snap.Available,
        configured = snap.Configured,
        lastCheckedAtUtc = snap.LastCheckedAtUtc,
        nextCheckAtUtc = snap.NextCheckAtUtc
    });
}).AllowAnonymous();

aiGroup.MapGet("/stock-gallery", async (
    string? query,
    int? page,
    int? perPage,
    bool? transparentOnly,
    string? lang,
    string? imageType,
    IStockMediaGalleryService galleryService,
    IStockGalleryHealthMonitor healthMonitor,
    CancellationToken ct) =>
{
    var isElements = string.Equals(imageType, "elements", StringComparison.OrdinalIgnoreCase);
    if (!isElements && !healthMonitor.GetSnapshot().Available)
    {
        return Results.Json(new { available = false, message = "Galeria temporariamente indisponível." }, statusCode: 503);
    }

    var res = await galleryService.SearchAsync(
        query,
        page ?? 1,
        perPage ?? 18,
        transparentOnly ?? false,
        lang,
        ct,
        imageType);
    return Results.Ok(res);
}).AllowAnonymous();

aiGroup.MapPost("/stock-gallery/import", async (
    StockGalleryImportRequest request,
    IStockMediaGalleryService galleryService,
    CancellationToken ct) =>
{
    try
    {
        var imported = await galleryService.ImportAsync(request, ct);
        return Results.Ok(imported);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization("media.write").DisableAntiforgery();

// 10. Social Mídia Studio — Áudio IA (ElevenLabs), Troca de Narrador, Músicas Free, Vídeo Curto IA e Mixagem Final MP4
aiGroup.MapGet("/social/voices", async (ISocialMediaStudioService social, CancellationToken ct) =>
{
    var catalog = await social.GetNarratorVoicesAsync(ct);
    return Results.Ok(catalog);
});

aiGroup.MapGet("/social/voices/{voiceId}/preview", async (string voiceId, string? locale, ISocialMediaStudioService social, CancellationToken ct) =>
{
    var bytes = await social.GetLocalizedVoicePreviewMp3Async(voiceId, locale ?? "pt-BR", ct);
    if (bytes is null || bytes.Length == 0)
        return Results.NotFound(new { message = "Amostra de voz temporariamente indisponível." });

    return Results.File(bytes, "audio/mpeg", $"voice_{voiceId}_{locale ?? "pt-BR"}.mp3");
});

aiGroup.MapGet("/social/sample-demo", async (string? locale, ISocialMediaStudioService social, CancellationToken ct) =>
{
    var bytes = await social.GetLocalizedSampleDemoMp3Async(locale ?? "pt-BR", ct);
    if (bytes is null || bytes.Length == 0)
        return Results.NotFound(new { message = "Amostra temporariamente indisponível." });

    return Results.File(bytes, "audio/mpeg", $"demo_{locale ?? "pt-BR"}.mp3");
});

aiGroup.MapGet("/social/free-music", (ISocialMediaStudioService social) =>
{
    return Results.Ok(new { tracks = social.GetFreeMusicCatalog() });
}).RequireAuthorization("media.read");

aiGroup.MapGet("/social/free-music/search", async (
    string? provider,
    string? query,
    string? category,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    var res = await social.SearchFreeMusicAsync(provider, query, category, ct);
    return Results.Ok(res);
}).RequireAuthorization("media.read");

aiGroup.MapPost("/social/free-music/import", async (
    ImportExternalMusicRequest request,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    try
    {
        var res = await social.ImportExternalFreeMusicAsync(request, ct);
        return Results.Ok(res);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization("media.write").DisableAntiforgery();

aiGroup.MapPost("/social/free-music/{trackId}", async (
    string trackId,
    int? durationSeconds,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    try
    {
        var res = await social.GenerateFreeMusicTrackAsync(trackId, durationSeconds ?? 15, ct);
        return Results.Ok(res);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization("media.write").DisableAntiforgery();

aiGroup.MapPost("/social/tts", async (
    SocialTtsRequest request,
    System.Security.Claims.ClaimsPrincipal user,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    if (!IsPaidOrAdminPrincipal(user))
        return Results.Json(new { message = "A geração de narração com IA é exclusiva do Plano Pago (Pro)." }, statusCode: StatusCodes.Status403Forbidden);

    if (string.IsNullOrWhiteSpace(request.Text))
        return Results.BadRequest(new { message = "Informe o texto para gerar o áudio." });

    try
    {
        var res = await social.GenerateTtsAsync(request, ct);
        return Results.Ok(res);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization("media.write").DisableAntiforgery();

aiGroup.MapPost("/social/voice-change", async (
    HttpRequest req,
    System.Security.Claims.ClaimsPrincipal user,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    if (!IsPaidOrAdminPrincipal(user))
        return Results.Json(new { message = "A troca de narrador com IA é exclusiva do Plano Pago (Pro)." }, statusCode: StatusCodes.Status403Forbidden);

    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo de áudio." });

    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "Envie um arquivo de áudio válido." });

    var targetVoice = form["targetVoice"].ToString().Trim();
    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    try
    {
        var res = await social.TransformVoiceAsync(ms.ToArray(), file.FileName, targetVoice, ct);
        return Results.Ok(res);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}).RequireAuthorization("media.write").DisableAntiforgery();

aiGroup.MapPost("/social/generate-video", async (
    SocialGenerateVideoRequest request,
    System.Security.Claims.ClaimsPrincipal user,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    if (!IsPaidOrAdminPrincipal(user))
        return Results.Json(new { message = "A geração de vídeo com IA é exclusiva do Plano Pago (Pro)." }, statusCode: StatusCodes.Status403Forbidden);

    if (string.IsNullOrWhiteSpace(request.Prompt))
        return Results.BadRequest(new { message = "Descreva o vídeo desejado." });

    var res = await social.GenerateShortVideoAsync(request, ct);
    return Results.Ok(res);
}).RequireAuthorization("media.write").DisableAntiforgery();

aiGroup.MapPost("/social/compose", async (
    HttpRequest req,
    ISocialMediaStudioService social,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie os dados do projeto." });

    var form = await req.ReadFormAsync(ct);
    byte[]? canvasBytes = null;
    var canvasFile = form.Files.GetFile("canvasImage");
    if (canvasFile is { Length: > 0 })
    {
        using var cms = new MemoryStream();
        await canvasFile.CopyToAsync(cms, ct);
        canvasBytes = cms.ToArray();
    }

    byte[]? videoBytes = null;
    string? videoName = null;
    var videoFile = form.Files.GetFile("videoFile");
    if (videoFile is { Length: > 0 })
    {
        using var vms = new MemoryStream();
        await videoFile.CopyToAsync(vms, ct);
        videoBytes = vms.ToArray();
        videoName = videoFile.FileName;
    }

    SocialVideoTrackSpec? videoSpec = null;
    var videoMetaJson = form["videoSpec"].ToString();
    if (!string.IsNullOrWhiteSpace(videoMetaJson))
    {
        videoSpec = System.Text.Json.JsonSerializer.Deserialize<SocialVideoTrackSpec>(
            videoMetaJson,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    var audioSpecsJson = form["audioSpecs"].ToString();
    var audioSpecs = !string.IsNullOrWhiteSpace(audioSpecsJson)
        ? System.Text.Json.JsonSerializer.Deserialize<List<SocialAudioTrackSpec>>(
            audioSpecsJson,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? []
        : [];

    var audioFiles = form.Files.GetFiles("audioFiles");
    var audioTracks = new List<(byte[] Bytes, string FileName, SocialAudioTrackSpec Spec)>();
    for (var i = 0; i < audioFiles.Count; i++)
    {
        var af = audioFiles[i];
        if (af.Length == 0) continue;
        using var ams = new MemoryStream();
        await af.CopyToAsync(ams, ct);
        var spec = i < audioSpecs.Count ? audioSpecs[i] : new SocialAudioTrackSpec();
        audioTracks.Add((ams.ToArray(), af.FileName, spec));
    }

    var width = int.TryParse(form["width"], out var w) ? w : 1080;
    var height = int.TryParse(form["height"], out var h) ? h : 1350;
    var totalDur = double.TryParse(form["totalDurationSeconds"], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 10.0;

    var composed = await social.ComposePostVideoAsync(
        canvasBytes, videoBytes, videoName, videoSpec, audioTracks, width, height, totalDur, ct);
    return Results.Ok(composed);
}).RequireAuthorization("media.write").DisableAntiforgery();

app.Run();

static async Task<IResult> ExecuteAiOperationAsync(
    string operation,
    IFormFile file,
    bool allowDevFallback,
    bool syncMainApi,
    string bearerToken,
    IAiImageEnhancerService enhancer,
    IObjectStorageService storage,
    IMainApiMetadataSync mainApi,
    Func<byte[], Task<AiEnhancementResult>> action,
    CancellationToken ct)
{
    var sw = Stopwatch.StartNew();

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var sourceBytes = await AiImageEnhancerService.EnsureImageSharpReadableAsync(ms.ToArray(), file.FileName, ct);

    var (srcW, srcH) = enhancer.GetDimensions(sourceBytes);
    if (srcW <= 0 || srcH <= 0)
    {
        return Results.BadRequest(new
        {
            message = "Formato de imagem não suportado ou arquivo corrompido. Envie uma imagem válida (PNG, JPG, WebP, AVIF, BMP, GIF)."
        });
    }
    var result = await action(sourceBytes);

    if (!result.Succeeded || result.OutputBytes is null)
    {
        return Results.BadRequest(new
        {
            provider = result.ProviderUsed,
            message = result.ErrorMessage ?? "Falha ao processar imagem com IA."
        });
    }

    var sourceStored = await storage.SaveAsync("ai/sources", $"src_{file.FileName}", sourceBytes, file.ContentType ?? "image/png", ct);
    var sourceKey = sourceStored.StorageKey;
    var outFileName = $"{Path.GetFileNameWithoutExtension(file.FileName)}_{operation}{result.FileExtension}";
    var outStored = await storage.SaveAsync("ai/outputs", outFileName, result.OutputBytes, result.ContentType, ct);
    var outKey = outStored.StorageKey;

    Guid? assetId = null;
    Guid? jobId = null;
    Guid? processedId = null;
    string? syncWarning = null;

    if (syncMainApi && !string.IsNullOrWhiteSpace(bearerToken))
    {
        (assetId, jobId, processedId, syncWarning) = await mainApi.RecordAiResultAsync(
            bearerToken, file.FileName, sourceKey, file.ContentType ?? "image/png", file.Length,
            srcW, srcH, outFileName, outKey, result.Format, result.Width, result.Height, result.OutputBytes.Length, ct: ct);
    }

    sw.Stop();

    return Results.Ok(new AiOperationResponse(
        Operation: operation,
        OriginalFileName: file.FileName,
        OriginalSizeBytes: file.Length,
        SourceWidth: srcW,
        SourceHeight: srcH,
        OutputFileName: outFileName,
        StorageKey: outKey,
        DownloadUrl: $"/api/v1/files/{outKey}",
        ContentType: result.ContentType,
        Format: result.Format,
        OutputWidth: result.Width,
        OutputHeight: result.Height,
        OutputSizeBytes: result.OutputBytes.Length,
        ProviderUsed: result.ProviderUsed,
        IsDevFallback: result.IsDevFallback,
        ElapsedMs: sw.ElapsedMilliseconds,
        MainApiMediaAssetId: assetId,
        MainApiJobId: jobId,
        MainApiProcessedImageId: processedId,
        SyncedWithMainApi: assetId.HasValue && jobId.HasValue && syncWarning is null,
        Note: result.Note,
        MainApiSyncWarning: syncWarning));
}

static string ExtractBearerToken(HttpRequest req)
{
    var header = req.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? header["Bearer ".Length..].Trim()
        : string.Empty;
}

static bool IsVideoFile(IFormFile file)
{
    if (file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        return true;

    var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
    return ext is ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".m4v";
}
