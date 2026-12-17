namespace AiImageStudioApi.Models;

public sealed class AiStudioOptions
{
    public const string SectionName = "AiStudio";

    public string MainApiBaseUrl { get; set; } = "http://localhost:8080";
    public string StoragePath { get; set; } = "storage";
    public string[] AllowedCorsOrigins { get; set; } = ["*"];

    // Motor Neural Open-Source Local (rembg ONNX — Arquitetura Híbrida custo $0)
    public string LocalNeuralEngineUrl { get; set; } = string.Empty;
    public string LocalNeuralDefaultModel { get; set; } = "birefnet-general-lite";

    // Provedores de IA do Plano Pro
    public string PhotoroomApiKey { get; set; } = string.Empty;
    public string PhotoroomBaseUrl { get; set; } = "https://image-api.photoroom.com";

    public string FalAiApiKey { get; set; } = string.Empty;
    public string FalAiUpscaleEndpoint { get; set; } = "https://fal.run/fal-ai/esrgan";

    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiImageModel { get; set; } = "gemini-2.5-flash-image";

    // OpenAI GPT (Decomposição de Flyers em Camadas)
    public string OpenAiApiKey { get; set; } = string.Empty;
    public string OpenAiModel { get; set; } = "gpt-4o-mini";

    // ElevenLabs API Oficial (Vozes Neurais Humanas HD + Speech-to-Speech Voice Changer)
    public string ElevenLabsApiKey { get; set; } = string.Empty;
    public string ElevenLabsModelId { get; set; } = "eleven_multilingual_v2";

    // Banco de Imagens Gratuito (Galeria Integrada — Pixabay)
    public string PixabayApiKey { get; set; } = string.Empty;

    // Bancos de Músicas Gratuitas / Domínio Público (Social Mídia — Freesound CC0 + Jamendo)
    public string FreesoundApiKey { get; set; } = string.Empty;
    public string JamendoClientId { get; set; } = string.Empty;

    // Cloudflare Workers AI (FLUX.1 [schnell] — 10k Neurons/dia grátis + ~$0.003/img)
    // Suporta Worker dedicado (delicate-surf-21c5) OU chamada direta à REST API da Cloudflare
    public string CloudflareAiWorkerUrl { get; set; } = string.Empty;
    public string CloudflareAiWorkerApiKey { get; set; } = string.Empty;
    public string CloudflareAiAccountId { get; set; } = string.Empty;
    public string CloudflareAiApiToken { get; set; } = string.Empty;
    public string CloudflareAiImageModel { get; set; } = "@cf/black-forest-labs/flux-1-schnell";
}

public sealed class JwtValidationOptions
{
    public const string SectionName = "OAuth2";

    public string Issuer { get; set; } = "MyImgTools.Auth";
    public string Audience { get; set; } = "MyImgTools.Api";
    public string SecretKey { get; set; } = string.Empty;
}
