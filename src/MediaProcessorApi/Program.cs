using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using Aplication.DTOs.Common;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.ProcessedImages;
using Aplication.Storage;
using Domain.Enums;
using MediaProcessorApi.Models;
using MediaProcessorApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.Configure<MediaProcessorOptions>(builder.Configuration.GetSection(MediaProcessorOptions.SectionName));
builder.Services.Configure<JwtValidationOptions>(builder.Configuration.GetSection(JwtValidationOptions.SectionName));

var r2Options = builder.Configuration.GetSection(CloudflareR2Options.SectionName).Get<CloudflareR2Options>()
    ?? new CloudflareR2Options();
var processorOptions = builder.Configuration.GetSection(MediaProcessorOptions.SectionName).Get<MediaProcessorOptions>()
    ?? new MediaProcessorOptions();
if (string.IsNullOrWhiteSpace(r2Options.LocalFallbackPath))
    r2Options.LocalFallbackPath = processorOptions.StoragePath;

builder.Services.AddSingleton(r2Options);
builder.Services.AddHttpClient<IObjectStorageService, CloudflareR2StorageService>();
builder.Services.AddSingleton<IFfmpegRunner, FfmpegRunner>();
builder.Services.AddSingleton<IImageProcessingEngine, ImageProcessingEngine>();
builder.Services.AddSingleton<ILocalMediaStorage, LocalMediaStorage>();
builder.Services.AddHttpClient<IMainApiMetadataClient, MainApiMetadataClient>();

// CORS para comunicação segura com front-ends externos (com Authorization: Bearer JWT)
builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        if (processorOptions.AllowedCorsOrigins.Contains("*"))
        {
            policy.AllowAnyOrigin()
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        }
        else
        {
            policy.WithOrigins(processorOptions.AllowedCorsOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        }
    });
});

// Proteção OAuth 2.0 Bearer (JWT) compartilhada com a MainApi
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
    foreach (var scope in new[] { "media.read", "media.write", "presets.read", "jobs.write", "images.write" })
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

app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        ctx.Response.Headers["X-Api-Version"] = "1.0";
        return Task.CompletedTask;
    });
    await next();
});

app.UseCors("FrontendPolicy");
// Front-end estático desabilitado temporariamente para testes de segurança
// app.UseDefaultFiles();
// app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Health check público (v1 + alias legado)
async Task<IResult> HandleHealth(IFfmpegRunner ffmpeg, IObjectStorageService storage, CancellationToken ct)
{
    var ffmpegAvailable = await ffmpeg.IsAvailableAsync(ct);
    return Results.Ok(new
    {
        service = "MediaProcessorApi",
        apiVersion = "v1",
        engine = "ImageSharp + FFmpeg (Self-Hosted)",
        storage = new
        {
            provider = storage.ProviderName,
            bucket = storage.BucketName,
            cloudflareR2Active = storage.IsCloudflareR2Active
        },
        ffmpegAvailable,
        supportedFormats = new[] { "WebP", "Jpeg", "Png", "Avif" },
        supportedMedia = new[] { "Image", "Video (Thumbnail)", "E-commerce Dual Storage (Thumb + ZIP)" },
        status = "Healthy",
        startedAtUtc,
        uptimeSeconds = Math.Round((DateTime.UtcNow - startedAtUtc).TotalSeconds, 1),
        timestampUtc = DateTime.UtcNow
    });
}
app.MapGet("/api/v1/health", HandleHealth);
app.MapGet("/health", HandleHealth);

// Proxy OAuth 2.0 para o front-end visual obter token na MainApi sem CORS
async Task<IResult> HandleAuthToken(
    HttpRequest httpRequest,
    IHttpClientFactory httpClientFactory,
    IOptions<MediaProcessorOptions> options,
    CancellationToken ct)
{
    using var reader = new StreamReader(httpRequest.Body);
    var rawJson = await reader.ReadToEndAsync(ct);

    var client = httpClientFactory.CreateClient();
    var targetUrl = $"{options.Value.MainApiBaseUrl.TrimEnd('/')}/api/v1/oauth/token";

    using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
    using var response = await client.PostAsync(targetUrl, content, ct);
    var responseBody = await response.Content.ReadAsStringAsync(ct);

    return Results.Content(responseBody, "application/json", Encoding.UTF8, (int)response.StatusCode);
}
app.MapPost("/api/v1/auth/token", HandleAuthToken);
app.MapPost("/auth/token", HandleAuthToken);

// Proxy autenticado para listar presets da MainApi no front-end de testes
async Task<IResult> HandlePresets(
    HttpRequest httpRequest,
    IMainApiMetadataClient mainApi,
    string? portalName,
    CancellationToken ct)
{
    var token = ExtractBearerToken(httpRequest);
    var presets = await mainApi.GetPresetsAsync(token, portalName, ct);
    return Results.Ok(presets);
}
app.MapGet("/api/v1/presets", HandlePresets).RequireAuthorization("presets.read");
app.MapGet("/presets", HandlePresets).RequireAuthorization("presets.read");

// Download/Preview de arquivo gerado direto do Cloudflare R2 (ou disco local fallback)
async Task<IResult> HandleGetFile(string storageKey, IObjectStorageService storage, CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(storageKey)
        || storageKey.Length > 512
        || storageKey.Contains("..", StringComparison.Ordinal)
        || storageKey.Contains('\\', StringComparison.Ordinal)
        || storageKey.StartsWith('/')
        || storageKey.Any(char.IsControl))
        return Results.BadRequest(new { message = "Chave de arquivo inválida." });

    var file = await storage.ReadAsync(storageKey, ct);
    if (file is null)
        return Results.NotFound();

    return Results.File(file.Value.Bytes, file.Value.ContentType, enableRangeProcessing: true);
}
app.MapGet("/api/v1/files/{*storageKey}", HandleGetFile).RequireAuthorization("media.read");
app.MapGet("/files/{*storageKey}", HandleGetFile).RequireAuthorization("media.read");

// Processar Imagem ou Vídeo para TODOS os presets de um Portal (e-commerce: Thumb + ZIP no R2)
async Task<IResult> HandleProcessPortal(
    HttpRequest httpRequest,
    IImageProcessingEngine engine,
    IFfmpegRunner ffmpeg,
    IObjectStorageService storage,
    IMainApiMetadataClient mainApi,
    CancellationToken ct)
{
    if (!httpRequest.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await httpRequest.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var portalName = form["portalName"].ToString().Trim();
    if (string.IsNullOrWhiteSpace(portalName))
        return Results.BadRequest(new { message = "O campo 'portalName' é obrigatório." });

    var cropMode = Enum.TryParse<CropMode>(form["cropMode"], true, out var parsedCrop) ? parsedCrop : CropMode.Smart;
    var customCrop = ParseCustomCrop(form);
    var videoTimestamp = TryParseDouble(form["videoTimestampSeconds"]) ?? 1.0;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var syncVal) || syncVal;

    var token = ExtractBearerToken(httpRequest);
    var presets = await mainApi.GetPresetsAsync(token, portalName, ct);
    if (presets.Count == 0)
        return Results.NotFound(new { message = $"Nenhum preset encontrado na MainApi para o portal '{portalName}'." });

    var specs = new List<ImageTransformSpec>();
    foreach (var p in presets)
    {
        var nameLow = (p.Name ?? string.Empty).ToLowerInvariant();
        var w = p.TargetDimensions.Width;
        var h = p.TargetDimensions.Height;

        var isVerticalOrVideoCover =
            p.ImageType == PresetImageType.VideoCover
            || nameLow.Contains("capa")
            || nameLow.Contains("video")
            || nameLow.Contains("vídeo")
            || nameLow.Contains("reel")
            || nameLow.Contains("tiktok")
            || nameLow.Contains("story")
            || nameLow.Contains("stories")
            || nameLow.Contains("celular")
            || nameLow.Contains("mobile")
            || nameLow.Contains("vertical")
            || (h > w * 1.15);

        var isBanner =
            !isVerticalOrVideoCover && (
                p.ImageType.ToString().Contains("Banner", StringComparison.OrdinalIgnoreCase)
                || nameLow.Contains("banner")
                || nameLow.Contains("vitrine")
                || nameLow.Contains("header")
                || nameLow.Contains("faixa")
                || (w > h * 1.35));

        if (isVerticalOrVideoCover)
        {
            var groupKey = $"vgroup:{p.Id:N}:{w}x{h}";
            var verticalPositions = new[] { ("Topo", "Top"), ("Meio", "Middle"), ("Baixo", "Bottom") };
            foreach (var (ptLabel, anchor) in verticalPositions)
            {
                specs.Add(new ImageTransformSpec(
                    Label: $"{p.Name} ({ptLabel})",
                    TargetWidth: w,
                    TargetHeight: h,
                    OutputFormat: p.OutputFormat,
                    Quality: p.Quality,
                    CropMode: CropMode.Fit,
                    CustomCropArea: customCrop,
                    BackgroundColorHex: p.BackgroundColorHex,
                    Platform: p.Platform,
                    ImageType: p.ImageType,
                    PlatformPresetId: p.Id,
                    IsThumbnail: p.ImageType is PresetImageType.Thumbnail or PresetImageType.VideoCover,
                    PlacementAnchor: anchor,
                    VariationGroupKey: groupKey));
            }
        }
        else if (isBanner)
        {
            var groupKey = $"bgroup:{p.Id:N}:{w}x{h}";
            var bannerPositions = new[] { ("Esquerda", "Left"), ("Centro", "Center"), ("Direita", "Right") };
            foreach (var (ptLabel, anchor) in bannerPositions)
            {
                specs.Add(new ImageTransformSpec(
                    Label: $"{p.Name} ({ptLabel})",
                    TargetWidth: w,
                    TargetHeight: h,
                    OutputFormat: p.OutputFormat,
                    Quality: p.Quality,
                    CropMode: CropMode.Fit,
                    CustomCropArea: customCrop,
                    BackgroundColorHex: p.BackgroundColorHex,
                    Platform: p.Platform,
                    ImageType: p.ImageType,
                    PlatformPresetId: p.Id,
                    IsThumbnail: false,
                    PlacementAnchor: anchor,
                    VariationGroupKey: groupKey));
            }
        }
        else
        {
            specs.Add(new ImageTransformSpec(
                Label: p.Name,
                TargetWidth: w,
                TargetHeight: h,
                OutputFormat: p.OutputFormat,
                Quality: p.Quality,
                CropMode: cropMode,
                CustomCropArea: customCrop,
                BackgroundColorHex: p.BackgroundColorHex,
                Platform: p.Platform,
                ImageType: p.ImageType,
                PlatformPresetId: p.Id,
                IsThumbnail: p.ImageType is PresetImageType.Thumbnail or PresetImageType.VideoCover));
        }
    }

    var result = await ExecuteProcessingBatchAsync(
        file, specs, portalName, cropMode, customCrop, videoTimestamp, syncMainApi, token,
        engine, ffmpeg, storage, mainApi, isEcommerceDualBundle: true, ct);

    return Results.Ok(result);
}
app.MapPost("/api/v1/process/portal", HandleProcessPortal).RequireAuthorization("media.write").DisableAntiforgery();
app.MapPost("/process/portal", HandleProcessPortal).RequireAuthorization("media.write").DisableAntiforgery();

// Processar Imagem ou Thumbnail de Vídeo com parâmetros customizados (salva no R2 + Thumb + ZIP)
async Task<IResult> HandleProcessCustom(
    HttpRequest httpRequest,
    IImageProcessingEngine engine,
    IFfmpegRunner ffmpeg,
    IObjectStorageService storage,
    IMainApiMetadataClient mainApi,
    CancellationToken ct)
{
    if (!httpRequest.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await httpRequest.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var width = int.TryParse(form["width"], out var w) && w > 0 ? w : 1200;
    var height = int.TryParse(form["height"], out var h) && h > 0 ? h : 1200;
    var format = Enum.TryParse<ImageFormat>(form["outputFormat"], true, out var f) ? f : ImageFormat.WebP;
    var quality = int.TryParse(form["quality"], out var q) ? Math.Clamp(q, 1, 100) : 85;
    var cropMode = Enum.TryParse<CropMode>(form["cropMode"], true, out var c) ? c : CropMode.Smart;
    var customCrop = ParseCustomCrop(form);
    var bgHex = string.IsNullOrWhiteSpace(form["backgroundColorHex"]) ? null : form["backgroundColorHex"].ToString().Trim();
    var videoTimestamp = TryParseDouble(form["videoTimestampSeconds"]) ?? 1.0;
    var isThumbnail = bool.TryParse(form["isThumbnail"], out var thumb) && thumb;
    var syncMainApi = !bool.TryParse(form["syncMainApi"], out var syncVal) || syncVal;

    var spec = new ImageTransformSpec(
        Label: $"Custom {width}x{height} ({format})",
        TargetWidth: width,
        TargetHeight: height,
        OutputFormat: format,
        Quality: quality,
        CropMode: cropMode,
        CustomCropArea: customCrop,
        BackgroundColorHex: bgHex,
        Platform: EcommercePlatform.Custom,
        ImageType: isThumbnail ? PresetImageType.Thumbnail : PresetImageType.ProductMain,
        PlatformPresetId: null,
        IsThumbnail: isThumbnail);

    var token = ExtractBearerToken(httpRequest);
    var result = await ExecuteProcessingBatchAsync(
        file, [spec], null, cropMode, customCrop, videoTimestamp, syncMainApi, token,
        engine, ffmpeg, storage, mainApi, isEcommerceDualBundle: false, ct);

    return Results.Ok(result);
}
app.MapPost("/api/v1/process/custom", HandleProcessCustom).RequireAuthorization("media.write").DisableAntiforgery();
app.MapPost("/process/custom", HandleProcessCustom).RequireAuthorization("media.write").DisableAntiforgery();

// Endpoint de Crop simultâneo nos 4 lados (início e fim de X e Y) + Resize opcional (estilo GIMP)
async Task<IResult> HandleEdgeCrop(
    HttpRequest httpRequest,
    IImageProcessingEngine engine,
    IObjectStorageService storage,
    CancellationToken ct)
{
    if (!httpRequest.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var form = await httpRequest.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var sourceBytes = ms.ToArray();

    var (srcW, srcH) = engine.GetImageDimensions(sourceBytes);

    var trimLeft = int.TryParse(form["trimLeft"], out var tl) ? Math.Max(0, tl) : 0;
    var trimRight = int.TryParse(form["trimRight"], out var tr) ? Math.Max(0, tr) : 0;
    var trimTop = int.TryParse(form["trimTop"], out var tt) ? Math.Max(0, tt) : 0;
    var trimBottom = int.TryParse(form["trimBottom"], out var tb) ? Math.Max(0, tb) : 0;

    if (trimLeft + trimRight >= srcW)
        return Results.BadRequest(new { message = $"A soma de trimLeft ({trimLeft}) + trimRight ({trimRight}) deve ser menor que a largura da imagem ({srcW}px)." });

    if (trimTop + trimBottom >= srcH)
        return Results.BadRequest(new { message = $"A soma de trimTop ({trimTop}) + trimBottom ({trimBottom}) deve ser menor que a altura da imagem ({srcH}px)." });

    int? resizeW = int.TryParse(form["resizeWidth"], out var rw) && rw > 0 ? rw : null;
    int? resizeH = int.TryParse(form["resizeHeight"], out var rh) && rh > 0 ? rh : null;
    var format = Enum.TryParse<ImageFormat>(form["outputFormat"], true, out var fmt) ? fmt : ImageFormat.WebP;
    var quality = int.TryParse(form["quality"], out var q) ? Math.Clamp(q, 1, 100) : 90;

    var croppedW = srcW - trimLeft - trimRight;
    var croppedH = srcH - trimTop - trimBottom;

    var output = await engine.CropByEdgesAsync(
        sourceBytes, trimLeft, trimRight, trimTop, trimBottom, resizeW, resizeH, format, quality, ct);

    var baseName = Path.GetFileNameWithoutExtension(file.FileName);
    var outFileName = $"{baseName}_crop_{output.Width}x{output.Height}{output.FileExtension}";
    var stored = await storage.SaveAsync("crops", outFileName, output.Bytes, output.ContentType, ct);

    return Results.Ok(new EdgeCropResponse(
        OriginalFileName: file.FileName,
        SourceWidth: srcW,
        SourceHeight: srcH,
        TrimLeft: trimLeft,
        TrimRight: trimRight,
        TrimTop: trimTop,
        TrimBottom: trimBottom,
        CroppedWidth: croppedW,
        CroppedHeight: croppedH,
        OutputFileName: outFileName,
        StorageKey: stored.StorageKey,
        DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
        ContentType: output.ContentType,
        Format: output.EffectiveFormat,
        OutputWidth: output.Width,
        OutputHeight: output.Height,
        OutputSizeBytes: output.Bytes.Length,
        StorageBucket: stored.BucketName,
        StoredInCloudflareR2: stored.StoredInCloudflareR2,
        Note: output.Note));
}
app.MapPost("/api/v1/crop", HandleEdgeCrop).RequireAuthorization("media.write").DisableAntiforgery();
app.MapPost("/crop", HandleEdgeCrop).RequireAuthorization("media.write").DisableAntiforgery();

// Filtra um pacote ZIP já gerado no R2 para baixar apenas as imagens selecionadas pelo usuário
app.MapPost("/api/v1/bundles/filter-zip", async (
    HttpRequest req,
    IObjectStorageService storage,
    CancellationToken ct) =>
{
    var body = await req.ReadFromJsonAsync<FilterZipRequest>(ct);
    if (body is null || string.IsNullOrWhiteSpace(body.ZipStorageKey))
        return Results.BadRequest(new { message = "zipStorageKey é obrigatório." });

    var sourceZip = await storage.ReadAsync(body.ZipStorageKey, ct);
    if (sourceZip is null)
        return Results.NotFound(new { message = "Pacote ZIP original não encontrado." });

    var selectedSet = (body.SelectedFileNames ?? [])
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Select(n => n.Trim())
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    if (selectedSet.Count == 0)
        return Results.File(sourceZip.Value.Bytes, "application/zip", body.OutputFileName ?? "pack_completo.zip");

    using var srcMs = new MemoryStream(sourceZip.Value.Bytes);
    using var srcArchive = new ZipArchive(srcMs, ZipArchiveMode.Read);
    using var outMs = new MemoryStream();
    using (var dstArchive = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var entry in srcArchive.Entries)
        {
            if (selectedSet.Contains(entry.FullName) || selectedSet.Contains(entry.Name))
            {
                var newEntry = dstArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                await using var inStream = entry.Open();
                await using var outStream = newEntry.Open();
                await inStream.CopyToAsync(outStream, ct);
            }
        }
    }

    return Results.File(outMs.ToArray(), "application/zip", body.OutputFileName ?? "pack_selecionados.zip");
}).RequireAuthorization("media.read");

app.Run();

static async Task<MediaProcessBatchResponse> ExecuteProcessingBatchAsync(
    IFormFile file,
    IReadOnlyList<ImageTransformSpec> specs,
    string? targetPortalName,
    CropMode cropMode,
    CropAreaDto? customCrop,
    double videoTimestampSeconds,
    bool syncMainApi,
    string bearerToken,
    IImageProcessingEngine engine,
    IFfmpegRunner ffmpeg,
    IObjectStorageService storage,
    IMainApiMetadataClient mainApi,
    bool isEcommerceDualBundle,
    CancellationToken ct)
{
    var isVideo = IsVideoFile(file);
    var mediaType = isVideo ? MediaType.Video : MediaType.Image;
    byte[] sourceImageBytes;

    if (isVideo)
    {
        var tempVideo = Path.Combine(Path.GetTempPath(), $"upload_{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
        try
        {
            await using (var fs = File.Create(tempVideo))
                await file.CopyToAsync(fs, ct);

            sourceImageBytes = await ffmpeg.ExtractVideoFrameAsync(tempVideo, videoTimestampSeconds, ct);
        }
        finally
        {
            if (File.Exists(tempVideo))
                File.Delete(tempVideo);
        }
    }
    else
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        sourceImageBytes = ms.ToArray();
    }

    var (srcWidth, srcHeight) = engine.GetImageDimensions(sourceImageBytes);
    var sourceStored = await storage.SaveAsync("sources", $"source_{file.FileName}", sourceImageBytes, file.ContentType ?? "image/png", ct);
    var sourceStorageKey = sourceStored.StorageKey;

    Guid? mainApiAssetId = null;
    Guid? mainApiJobId = null;
    string? syncWarning = null;

    if (syncMainApi)
    {
        try
        {
            var asset = await mainApi.CreateMediaAssetAsync(bearerToken, new CreateMediaAssetRequest(
                OriginalFileName: file.FileName,
                StorageKey: sourceStorageKey,
                ContentType: string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
                MediaType: mediaType,
                FileSizeBytes: file.Length,
                Dimensions: new DimensionsDto(srcWidth, srcHeight),
                DurationSeconds: isVideo ? videoTimestampSeconds : null), ct);

            mainApiAssetId = asset.Id;

            var job = await mainApi.CreateJobAsync(bearerToken, new CreateImageProcessingJobRequest(
                MediaAssetId: asset.Id,
                CropMode: cropMode,
                CustomCropArea: customCrop,
                VideoTimestampSeconds: isVideo ? videoTimestampSeconds : null,
                TargetPortalName: targetPortalName,
                TargetPresetIds: specs.Where(s => s.PlatformPresetId.HasValue).Select(s => s.PlatformPresetId!.Value).ToList()), ct);

            mainApiJobId = job.Id;
            await mainApi.StartJobAsync(bearerToken, job.Id, ct);
        }
        catch (Exception ex)
        {
            syncWarning = $"Processado, mas falhou ao registrar metadados na MainApi: {ex.Message}";
        }
    }

    var outputs = new List<GeneratedMediaItem>();
    var generatedEntries = new List<(ImageTransformSpec Spec, ImageTransformOutput Transformed, string OutFileName, string ThumbKey)>();
    var baseName = Path.GetFileNameWithoutExtension(file.FileName);

    string? zipStorageKey = null;
    long? zipSizeBytes = null;

    try
    {
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var spec in specs)
            {
                var transformed = await engine.ProcessImageAsync(sourceImageBytes, spec, ct);
                var anchorTag = string.IsNullOrWhiteSpace(spec.PlacementAnchor) ? string.Empty : $"_{spec.PlacementAnchor}";
                var rawOutName = $"{baseName}_{spec.ImageType}{anchorTag}_{transformed.Width}x{transformed.Height}{transformed.FileExtension}";
                var outFileName = usedNames.Add(rawOutName)
                    ? rawOutName
                    : $"{baseName}_{spec.ImageType}_{transformed.Width}x{transformed.Height}_{Guid.NewGuid().ToString("N")[..6]}{transformed.FileExtension}";

                // 1) Sempre gera uma pequena miniatura (Thumb max 320x320 WebP) no bucket
                var thumbSpec = new ImageTransformSpec(
                    Label: "PreviewThumb",
                    TargetWidth: 320,
                    TargetHeight: 320,
                    OutputFormat: ImageFormat.WebP,
                    Quality: 75,
                    CropMode: CropMode.Fit,
                    BackgroundColorHex: spec.BackgroundColorHex,
                    Platform: spec.Platform,
                    ImageType: PresetImageType.Thumbnail,
                    IsThumbnail: true);
                var thumbOut = await engine.ProcessImageAsync(transformed.Bytes, thumbSpec, ct);
                var thumbStored = await storage.SaveAsync("thumbs", $"thumb_{Path.GetFileNameWithoutExtension(outFileName)}.webp", thumbOut.Bytes, "image/webp", ct);

                // 2) Adiciona a imagem completa gerada ao arquivo .zip
                var entry = archive.CreateEntry(outFileName, CompressionLevel.Optimal);
                await using (var entryStream = entry.Open())
                {
                    await entryStream.WriteAsync(transformed.Bytes, ct);
                }

                generatedEntries.Add((spec, transformed, outFileName, thumbStored.StorageKey));
            }
        }

        // Salva o pacote .ZIP completo no bucket Cloudflare R2 (myimagetools)
        var zipBytes = zipStream.ToArray();
        var portalSlug = string.IsNullOrWhiteSpace(targetPortalName) ? "custom" : targetPortalName.ToLowerInvariant().Replace(' ', '-');
        var zipStored = await storage.SaveAsync("bundles", $"{baseName}_{portalSlug}_ecommerce.zip", zipBytes, "application/zip", ct);
        zipStorageKey = zipStored.StorageKey;
        zipSizeBytes = zipBytes.Length;

        foreach (var (spec, transformed, outFileName, thumbKey) in generatedEntries)
        {
            // Para e-commerce multi-preset: salva de 2 formas no bucket (Thumb pequena + pacote ZIP).
            // Para avulso/custom: também salva o arquivo individual para download direto.
            var effectiveStorageKey = isEcommerceDualBundle
                ? zipStorageKey
                : (await storage.SaveAsync("outputs", outFileName, transformed.Bytes, transformed.ContentType, ct)).StorageKey;

            Guid? processedImageId = null;
            if (mainApiAssetId.HasValue && mainApiJobId.HasValue)
            {
                try
                {
                    var registered = await mainApi.CreateProcessedImageAsync(bearerToken, new CreateProcessedImageRequest(
                        MediaAssetId: mainApiAssetId.Value,
                        ProcessingJobId: mainApiJobId.Value,
                        Platform: spec.Platform,
                        FileName: outFileName,
                        StorageKey: effectiveStorageKey,
                        Format: transformed.EffectiveFormat,
                        Dimensions: new DimensionsDto(transformed.Width, transformed.Height),
                        FileSizeBytes: transformed.Bytes.Length,
                        IsThumbnail: spec.IsThumbnail || isVideo,
                        PlatformPresetId: spec.PlatformPresetId,
                        ThumbnailStorageKey: thumbKey,
                        ZipArchiveStorageKey: zipStorageKey), ct);

                    processedImageId = registered.Id;
                }
                catch (Exception ex)
                {
                    syncWarning ??= $"Erro ao registrar ProcessedImage na MainApi: {ex.Message}";
                }
            }

            outputs.Add(new GeneratedMediaItem(
                Label: spec.Label,
                FileName: outFileName,
                StorageKey: effectiveStorageKey,
                DownloadUrl: isEcommerceDualBundle ? $"/api/v1/files/{thumbKey}" : $"/api/v1/files/{effectiveStorageKey}",
                ContentType: transformed.ContentType,
                Format: transformed.EffectiveFormat,
                ImageType: spec.ImageType,
                Platform: spec.Platform,
                Width: transformed.Width,
                Height: transformed.Height,
                FileSizeBytes: transformed.Bytes.Length,
                IsThumbnail: spec.IsThumbnail || isVideo,
                PlatformPresetId: spec.PlatformPresetId,
                MainApiProcessedImageId: processedImageId,
                Note: isEcommerceDualBundle
                    ? $"Salvo no bucket '{storage.BucketName}' como Miniatura (Thumb) + Pacote ZIP."
                    : transformed.Note,
                ThumbnailStorageKey: thumbKey,
                ThumbnailDownloadUrl: $"/api/v1/files/{thumbKey}",
                VariationGroupKey: spec.VariationGroupKey));
        }

        if (mainApiJobId.HasValue)
        {
            try { await mainApi.CompleteJobAsync(bearerToken, mainApiJobId.Value, ct); }
            catch (Exception ex) { syncWarning ??= $"Erro ao concluir job na MainApi: {ex.Message}"; }
        }
    }
    catch (Exception ex)
    {
        if (mainApiJobId.HasValue)
        {
            try { await mainApi.FailJobAsync(bearerToken, mainApiJobId.Value, ex.Message, ct); } catch { }
        }
        throw;
    }

    return new MediaProcessBatchResponse(
        OriginalFileName: file.FileName,
        MediaType: mediaType,
        OriginalSizeBytes: file.Length,
        SourceWidth: srcWidth,
        SourceHeight: srcHeight,
        VideoTimestampSeconds: isVideo ? videoTimestampSeconds : null,
        TargetPortalName: targetPortalName,
        MainApiMediaAssetId: mainApiAssetId,
        MainApiJobId: mainApiJobId,
        SyncedWithMainApi: mainApiAssetId.HasValue && mainApiJobId.HasValue && syncWarning is null,
        MainApiSyncWarning: syncWarning,
        Outputs: outputs,
        ZipArchiveStorageKey: zipStorageKey,
        ZipArchiveDownloadUrl: zipStorageKey is null ? null : $"/api/v1/files/{zipStorageKey}",
        ZipArchiveSizeBytes: zipSizeBytes,
        StorageBucket: storage.BucketName,
        StorageProvider: storage.ProviderName,
        StoredInCloudflareR2: storage.IsCloudflareR2Active);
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

static CropAreaDto? ParseCustomCrop(IFormCollection form)
{
    if (int.TryParse(form["cropX"], out var x) &&
        int.TryParse(form["cropY"], out var y) &&
        int.TryParse(form["cropWidth"], out var w) &&
        int.TryParse(form["cropHeight"], out var h) &&
        w > 0 && h > 0)
    {
        return new CropAreaDto(Math.Max(0, x), Math.Max(0, y), w, h);
    }

    return null;
}

static double? TryParseDouble(string? raw) =>
    double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var val) ? val : null;
