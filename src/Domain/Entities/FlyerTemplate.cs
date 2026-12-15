using Domain.Common;

namespace Domain.Entities;

/// <summary>
/// Modelo oculto de Flyer alimentado automaticamente pelas criações dos usuários,
/// sempre anonimizado (sem dados pessoais/comerciais do autor e com publicidade substituída por texto aleatório).
/// </summary>
public class FlyerTemplate : EntityBase
{
    public string Category { get; private set; } = "promocional";
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }
    public string PrimaryColorHex { get; private set; } = "#4F46E5";
    public string SecondaryColorHex { get; private set; } = "#06B6D4";
    public string BackgroundStyle { get; private set; } = string.Empty;
    public int LayerCount { get; private set; }
    public string SanitizedLayoutJson { get; private set; } = "{}";
    public string LayoutSignatureHash { get; private set; } = string.Empty;

    private FlyerTemplate() { }

    public FlyerTemplate(
        string category,
        int canvasWidth,
        int canvasHeight,
        string primaryColorHex,
        string secondaryColorHex,
        string backgroundStyle,
        int layerCount,
        string sanitizedLayoutJson,
        string layoutSignatureHash)
    {
        Category = string.IsNullOrWhiteSpace(category) ? "promocional" : category.Trim().ToLowerInvariant();
        CanvasWidth = Math.Clamp(canvasWidth, 320, 4096);
        CanvasHeight = Math.Clamp(canvasHeight, 320, 4096);
        PrimaryColorHex = string.IsNullOrWhiteSpace(primaryColorHex) ? "#4F46E5" : primaryColorHex.Trim();
        SecondaryColorHex = string.IsNullOrWhiteSpace(secondaryColorHex) ? "#06B6D4" : secondaryColorHex.Trim();
        BackgroundStyle = backgroundStyle?.Trim() ?? string.Empty;
        LayerCount = Math.Max(1, layerCount);
        SanitizedLayoutJson = string.IsNullOrWhiteSpace(sanitizedLayoutJson) ? "{}" : sanitizedLayoutJson;
        LayoutSignatureHash = layoutSignatureHash?.Trim() ?? string.Empty;
    }
}
