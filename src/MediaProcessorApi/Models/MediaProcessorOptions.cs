namespace MediaProcessorApi.Models;

public sealed class MediaProcessorOptions
{
    public const string SectionName = "MediaProcessor";

    public string MainApiBaseUrl { get; set; } = "http://localhost:8080";
    public string StoragePath { get; set; } = "storage";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public long MaxUploadSizeBytes { get; set; } = 100 * 1024 * 1024; // 100 MB
    public string[] AllowedCorsOrigins { get; set; } = ["*"];
}

public sealed class JwtValidationOptions
{
    public const string SectionName = "OAuth2";

    public string Issuer { get; set; } = "MyImgTools.Auth";
    public string Audience { get; set; } = "MyImgTools.Api";
    public string SecretKey { get; set; } = string.Empty;
}
