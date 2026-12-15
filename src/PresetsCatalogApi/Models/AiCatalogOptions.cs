namespace PresetsCatalogApi.Models;

public sealed class AiCollectorOptions
{
    public const string SectionName = "AiCollector";

    public string Provider { get; set; } = "Gemini";
    public string Model { get; set; } = "gemini-2.5-flash";
    public string ApiKey { get; set; } = string.Empty;
    public string MainApiBaseUrl { get; set; } = "http://localhost:8080";
    public string OAuthClientId { get; set; } = "myimgtools-catalog";
    public string OAuthClientSecret { get; set; } = "catalog-dev-secret-2026";
    public string OAuthScope { get; set; } = "presets.read presets.write";
    public bool EnableScheduledSync { get; set; } = true;
    public int SyncIntervalDays { get; set; } = 7;
    public bool RunOnStartup { get; set; } = false;
}

public sealed class JwtValidationOptions
{
    public const string SectionName = "OAuth2";

    public string Issuer { get; set; } = "MyImgTools.Auth";
    public string Audience { get; set; } = "MyImgTools.Api";
    public string SecretKey { get; set; } = string.Empty;
}
