namespace ImageConverterApi.Models;

public sealed class ImageConverterOptions
{
    public const string SectionName = "ImageConverter";

    public string MainApiBaseUrl { get; set; } = "http://localhost:8080";
    public string StoragePath { get; set; } = "storage";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string[] AllowedCorsOrigins { get; set; } = ["*"];
}

public sealed class JwtValidationOptions
{
    public const string SectionName = "OAuth2";

    public string Issuer { get; set; } = "MyImgTools.Auth";
    public string Audience { get; set; } = "MyImgTools.Api";
    public string SecretKey { get; set; } = string.Empty;
}

public sealed record ConvertedImageOutput(
    byte[] Bytes,
    string TargetFormat,
    string ContentType,
    string FileExtension,
    int Width,
    int Height,
    int[]? IconSizes = null,
    string? Note = null);

public sealed record ConvertSingleResponse(
    string OriginalFileName,
    long OriginalSizeBytes,
    int SourceWidth,
    int SourceHeight,
    string OutputFileName,
    string TargetFormat,
    string ContentType,
    string StorageKey,
    string DownloadUrl,
    int OutputWidth,
    int OutputHeight,
    long OutputSizeBytes,
    int[]? IconSizes,
    string StorageBucket,
    bool StoredInCloudflareR2,
    long ElapsedMs,
    string? Note);

public sealed record ConvertBatchItem(
    string OutputFileName,
    string TargetFormat,
    string ContentType,
    string StorageKey,
    string DownloadUrl,
    int OutputWidth,
    int OutputHeight,
    long OutputSizeBytes,
    int[]? IconSizes,
    string? Note);

public sealed record ConvertBatchResponse(
    string OriginalFileName,
    long OriginalSizeBytes,
    int SourceWidth,
    int SourceHeight,
    string ZipArchiveStorageKey,
    string ZipArchiveDownloadUrl,
    long ZipArchiveSizeBytes,
    string StorageBucket,
    bool StoredInCloudflareR2,
    long ElapsedMs,
    IReadOnlyList<ConvertBatchItem> Outputs);

public sealed record ConvertMultiFileItem(
    string OriginalFileName,
    string OutputFileName,
    string TargetFormat,
    string ContentType,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    long OriginalSizeBytes,
    long OutputSizeBytes,
    string? Note);

public sealed record ConvertMultiFilesResponse(
    int FileCount,
    string TargetFormat,
    string ZipFileName,
    string ZipArchiveStorageKey,
    string ZipArchiveDownloadUrl,
    long ZipArchiveSizeBytes,
    string StorageBucket,
    bool StoredInCloudflareR2,
    long ElapsedMs,
    IReadOnlyList<ConvertMultiFileItem> Outputs);
