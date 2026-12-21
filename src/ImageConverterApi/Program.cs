using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using Aplication.Storage;
using ImageConverterApi.Models;
using ImageConverterApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

const int MaxMultiFilesBatch = 30;
const long MaxBatchUploadBytes = 150L * 1024 * 1024;

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = MaxBatchUploadBytes;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = MaxBatchUploadBytes;
    options.ValueCountLimit = 2048;
});

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.Configure<ImageConverterOptions>(builder.Configuration.GetSection(ImageConverterOptions.SectionName));
builder.Services.Configure<JwtValidationOptions>(builder.Configuration.GetSection(JwtValidationOptions.SectionName));

var converterOptions = builder.Configuration.GetSection(ImageConverterOptions.SectionName).Get<ImageConverterOptions>()
    ?? new ImageConverterOptions();
var r2Options = builder.Configuration.GetSection(CloudflareR2Options.SectionName).Get<CloudflareR2Options>()
    ?? new CloudflareR2Options();
if (string.IsNullOrWhiteSpace(r2Options.LocalFallbackPath))
    r2Options.LocalFallbackPath = converterOptions.StoragePath;

builder.Services.AddSingleton(r2Options);
builder.Services.AddHttpClient<IObjectStorageService, CloudflareR2StorageService>();
builder.Services.AddSingleton<IImageFormatConverterService, ImageFormatConverterService>();

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        if (converterOptions.AllowedCorsOrigins.Contains("*"))
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        else
            policy.WithOrigins(converterOptions.AllowedCorsOrigins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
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

// Versionamento v1 + header X-Api-Version + UTF-8 antes do UseRouting
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        ctx.Response.Headers["X-Api-Version"] = "1.0";
        var ct = ctx.Response.ContentType;
        if (!string.IsNullOrWhiteSpace(ct)
            && !ct.Contains("charset=", StringComparison.OrdinalIgnoreCase)
            && (ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
                || ct.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase)
                || ct.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.ContentType = $"{ct}; charset=utf-8";
        }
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
app.UseAuthentication();
app.UseAuthorization();

// Health check público
app.MapGet("/health", async (IImageFormatConverterService converter, IObjectStorageService storage, CancellationToken ct) => Results.Ok(new
{
    service = "ImageConverterApi",
    apiVersion = "v1",
    engine = "ImageSharp + Native Multi-Size ICO + FFmpeg (AVIF)",
    ffmpegAvailable = await converter.IsFfmpegAvailableAsync(ct),
    supportedFormats = converter.SupportedFormats,
    storage = new
    {
        provider = storage.ProviderName,
        bucket = storage.BucketName,
        cloudflareR2Active = storage.IsCloudflareR2Active
    },
    status = "Healthy",
    startedAtUtc,
    uptimeSeconds = Math.Round((DateTime.UtcNow - startedAtUtc).TotalSeconds, 1)
}));

// Catálogo de formatos suportados
app.MapGet("/formats", (IImageFormatConverterService converter) => Results.Ok(new
{
    formats = converter.SupportedFormats,
    icoPresetSizes = new[] { 16, 32, 48, 64, 128, 256 },
    defaultIcoSizes = new[] { 16, 32, 48, 256 }
}));

// Download autenticado direto do Cloudflare R2 (ou fallback local) com validação contra Path Traversal
app.MapGet("/files/{*storageKey}", async (string storageKey, IObjectStorageService storage, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(storageKey)
        || storageKey.Length > 512
        || storageKey.Contains("..", StringComparison.Ordinal)
        || storageKey.Contains('\\', StringComparison.Ordinal)
        || storageKey.StartsWith('/')
        || storageKey.Any(char.IsControl))
        return Results.BadRequest(new { message = "Chave de arquivo inválida." });

    var file = await storage.ReadAsync(storageKey, ct);
    if (file is null) return Results.NotFound();

    return Results.File(file.Value.Bytes, file.Value.ContentType, enableRangeProcessing: true);
}).RequireAuthorization("media.read");

// Conversão individual (ex.: PNG/JPG/WebP -> .ICO, .AVIF, .BMP, .GIF, .TIFF, .TGA, etc.)
app.MapPost("/convert", async (
    HttpRequest req,
    IImageFormatConverterService converter,
    IObjectStorageService storage,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var sw = Stopwatch.StartNew();
    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var targetFormat = form["targetFormat"].ToString().Trim();
    if (string.IsNullOrWhiteSpace(targetFormat))
        return Results.BadRequest(new { message = "O campo 'targetFormat' é obrigatório (ex.: ico, webp, png, jpg, avif, bmp, gif, tiff, tga)." });

    var quality = int.TryParse(form["quality"], out var q) ? q : 88;
    int? resizeW = int.TryParse(form["resizeWidth"], out var rw) && rw > 0 ? rw : null;
    int? resizeH = int.TryParse(form["resizeHeight"], out var rh) && rh > 0 ? rh : null;
    var icoSizes = ParseIcoSizes(form["icoSizes"]);

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var sourceBytes = ms.ToArray();

    var (srcW, srcH) = converter.GetDimensions(sourceBytes);

    ConvertedImageOutput converted;
    try
    {
        converted = await converter.ConvertAsync(sourceBytes, targetFormat, quality, resizeW, resizeH, icoSizes, ct);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }

    var baseName = Path.GetFileNameWithoutExtension(file.FileName);
    var outFileName = $"{baseName}_converted{converted.FileExtension}";
    var stored = await storage.SaveAsync("converted", outFileName, converted.Bytes, converted.ContentType, ct);

    sw.Stop();

    return Results.Ok(new ConvertSingleResponse(
        OriginalFileName: file.FileName,
        OriginalSizeBytes: file.Length,
        SourceWidth: srcW,
        SourceHeight: srcH,
        OutputFileName: outFileName,
        TargetFormat: converted.TargetFormat,
        ContentType: converted.ContentType,
        StorageKey: stored.StorageKey,
        DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
        OutputWidth: converted.Width,
        OutputHeight: converted.Height,
        OutputSizeBytes: converted.Bytes.Length,
        IconSizes: converted.IconSizes,
        StorageBucket: stored.BucketName,
        StoredInCloudflareR2: stored.StoredInCloudflareR2,
        ElapsedMs: sw.ElapsedMilliseconds,
        Note: converted.Note));
}).RequireAuthorization("media.write").DisableAntiforgery();

// Conversão em lote para múltiplos formatos simultâneos + pacote .ZIP no Cloudflare R2
app.MapPost("/convert/batch", async (
    HttpRequest req,
    IImageFormatConverterService converter,
    IObjectStorageService storage,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie o arquivo via multipart/form-data." });

    var sw = Stopwatch.StartNew();
    var form = await req.ReadFormAsync(ct);
    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { message = "O campo 'file' é obrigatório." });

    var rawFormats = form["targetFormats"].ToString();
    var formats = rawFormats.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(f => f.TrimStart('.').ToLowerInvariant())
        .Distinct()
        .ToArray();

    if (formats.Length == 0)
        return Results.BadRequest(new { message = "Informe 'targetFormats' (ex.: ico,webp,png,jpg)." });

    var quality = int.TryParse(form["quality"], out var q) ? q : 88;
    int? resizeW = int.TryParse(form["resizeWidth"], out var rw) && rw > 0 ? rw : null;
    int? resizeH = int.TryParse(form["resizeHeight"], out var rh) && rh > 0 ? rh : null;
    var icoSizes = ParseIcoSizes(form["icoSizes"]);

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms, ct);
    var sourceBytes = ms.ToArray();

    var (srcW, srcH) = converter.GetDimensions(sourceBytes);
    var baseName = Path.GetFileNameWithoutExtension(file.FileName);
    var items = new List<ConvertBatchItem>();

    using var zipStream = new MemoryStream();
    using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
    {
        foreach (var fmt in formats)
        {
            ConvertedImageOutput converted;
            try
            {
                converted = await converter.ConvertAsync(sourceBytes, fmt, quality, resizeW, resizeH, icoSizes, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            var outFileName = $"{baseName}{converted.FileExtension}";
            var stored = await storage.SaveAsync("converted", outFileName, converted.Bytes, converted.ContentType, ct);

            var entry = archive.CreateEntry(outFileName, CompressionLevel.Optimal);
            await using (var entryStream = entry.Open())
            {
                await entryStream.WriteAsync(converted.Bytes, ct);
            }

            items.Add(new ConvertBatchItem(
                OutputFileName: outFileName,
                TargetFormat: converted.TargetFormat,
                ContentType: converted.ContentType,
                StorageKey: stored.StorageKey,
                DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
                OutputWidth: converted.Width,
                OutputHeight: converted.Height,
                OutputSizeBytes: converted.Bytes.Length,
                IconSizes: converted.IconSizes,
                Note: converted.Note));
        }
    }

    var zipBytes = zipStream.ToArray();
    var zipStored = await storage.SaveAsync("converted/bundles", $"{baseName}_converted_pack.zip", zipBytes, "application/zip", ct);

    sw.Stop();

    return Results.Ok(new ConvertBatchResponse(
        OriginalFileName: file.FileName,
        OriginalSizeBytes: file.Length,
        SourceWidth: srcW,
        SourceHeight: srcH,
        ZipArchiveStorageKey: zipStored.StorageKey,
        ZipArchiveDownloadUrl: $"/api/v1/files/{zipStored.StorageKey}",
        ZipArchiveSizeBytes: zipBytes.Length,
        StorageBucket: zipStored.BucketName,
        StoredInCloudflareR2: zipStored.StoredInCloudflareR2,
        ElapsedMs: sw.ElapsedMilliseconds,
        Outputs: items));
}).RequireAuthorization("media.write").DisableAntiforgery();

// Conversão de múltiplos arquivos (até 30 por vez) direto para um único formato selecionado -> arquivo .ZIP final
app.MapPost("/convert/multi-files", async (
    HttpRequest req,
    IImageFormatConverterService converter,
    IObjectStorageService storage,
    CancellationToken ct) =>
{
    if (!req.HasFormContentType)
        return Results.BadRequest(new { message = "Envie os arquivos via multipart/form-data." });

    var sw = Stopwatch.StartNew();
    var form = await req.ReadFormAsync(ct);

    var uploadedFiles = form.Files.Where(f => f.Length > 0).ToList();
    if (uploadedFiles.Count == 0)
        return Results.BadRequest(new { message = "Envie ao menos 1 imagem para conversão." });

    if (uploadedFiles.Count > MaxMultiFilesBatch)
        return Results.BadRequest(new { message = $"O limite máximo é de {MaxMultiFilesBatch} arquivos por conversão." });

    var targetFormat = form["targetFormat"].ToString().Trim();
    if (string.IsNullOrWhiteSpace(targetFormat))
        return Results.BadRequest(new { message = "O campo 'targetFormat' é obrigatório (ex.: webp, png, jpg, avif, ico, bmp, gif, tiff, tga)." });

    var quality = int.TryParse(form["quality"], out var q) ? q : 88;
    int? resizeW = int.TryParse(form["resizeWidth"], out var rw) && rw > 0 ? rw : null;
    int? resizeH = int.TryParse(form["resizeHeight"], out var rh) && rh > 0 ? rh : null;
    var icoSizes = ParseIcoSizes(form["icoSizes"]);

    var items = new List<ConvertMultiFileItem>(uploadedFiles.Count);
    var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    string normalizedFormat = targetFormat.TrimStart('.').ToLowerInvariant();

    using var zipStream = new MemoryStream();
    using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
    {
        foreach (var file in uploadedFiles)
        {
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var sourceBytes = ms.ToArray();

            int srcW;
            int srcH;
            try
            {
                (srcW, srcH) = converter.GetDimensions(sourceBytes);
            }
            catch (Exception)
            {
                return Results.BadRequest(new { message = $"Não foi possível ler a imagem '{file.FileName}'. Verifique se o arquivo é uma imagem válida." });
            }

            ConvertedImageOutput converted;
            try
            {
                converted = await converter.ConvertAsync(sourceBytes, targetFormat, quality, resizeW, resizeH, icoSizes, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            normalizedFormat = converted.TargetFormat;

            var rawBaseName = Path.GetFileNameWithoutExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(rawBaseName)) rawBaseName = "imagem";
            var candidateName = $"{rawBaseName}{converted.FileExtension}";
            var suffix = 2;
            while (!usedEntryNames.Add(candidateName))
            {
                candidateName = $"{rawBaseName}_{suffix}{converted.FileExtension}";
                suffix++;
            }

            var entry = archive.CreateEntry(candidateName, CompressionLevel.Optimal);
            await using (var entryStream = entry.Open())
            {
                await entryStream.WriteAsync(converted.Bytes, ct);
            }

            items.Add(new ConvertMultiFileItem(
                OriginalFileName: file.FileName,
                OutputFileName: candidateName,
                TargetFormat: converted.TargetFormat,
                ContentType: converted.ContentType,
                SourceWidth: srcW,
                SourceHeight: srcH,
                OutputWidth: converted.Width,
                OutputHeight: converted.Height,
                OriginalSizeBytes: file.Length,
                OutputSizeBytes: converted.Bytes.Length,
                Note: converted.Note));
        }
    }

    var zipBytes = zipStream.ToArray();
    var zipFileName = $"myimgtools_{uploadedFiles.Count}_arquivos_{normalizedFormat}.zip";
    var zipStored = await storage.SaveAsync("converted/multi", zipFileName, zipBytes, "application/zip", ct);

    sw.Stop();

    return Results.Ok(new ConvertMultiFilesResponse(
        FileCount: items.Count,
        TargetFormat: normalizedFormat,
        ZipFileName: zipFileName,
        ZipArchiveStorageKey: zipStored.StorageKey,
        ZipArchiveDownloadUrl: $"/api/v1/files/{zipStored.StorageKey}",
        ZipArchiveSizeBytes: zipBytes.Length,
        StorageBucket: zipStored.BucketName,
        StoredInCloudflareR2: zipStored.StoredInCloudflareR2,
        ElapsedMs: sw.ElapsedMilliseconds,
        Outputs: items));
}).RequireAuthorization("media.write").DisableAntiforgery();

app.Run();

static int[]? ParseIcoSizes(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    var parsed = raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
        .Select(s => int.TryParse(s, out var v) ? v : 0)
        .Where(v => v is >= 16 and <= 256)
        .Distinct()
        .OrderBy(v => v)
        .ToArray();
    return parsed.Length > 0 ? parsed : null;
}
