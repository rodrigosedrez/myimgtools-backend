namespace MainApi.Services;

public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    public string PresetsCatalogBaseUrl { get; set; } = "http://presetscatalogapi:8081";
    public string MediaProcessorBaseUrl { get; set; } = "http://mediaprocessorapi:8082";
    public string AiImageStudioBaseUrl { get; set; } = "http://aiimagestudioapi:8083";
    public string ImageConverterBaseUrl { get; set; } = "http://imageconverterapi:8084";
}
