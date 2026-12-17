using AiImageStudioApi.Models;
using Microsoft.Extensions.Options;

namespace AiImageStudioApi.Services;

public interface IAiStudioRuntimeConfig
{
    string LocalNeuralEngineUrl { get; }
    string LocalNeuralDefaultModel { get; }
    bool LocalNeuralConfigured { get; }

    string PhotoroomApiKey { get; }
    string PhotoroomBaseUrl { get; }
    bool PhotoroomConfigured { get; }

    string FalAiApiKey { get; }
    string FalAiUpscaleEndpoint { get; }
    bool FalAiConfigured { get; }

    string GeminiApiKey { get; }
    string GeminiImageModel { get; }
    bool GeminiConfigured { get; }

    string OpenAiApiKey { get; }
    string OpenAiModel { get; }
    bool OpenAiConfigured { get; }

    string ElevenLabsApiKey { get; }
    string ElevenLabsModelId { get; }
    bool ElevenLabsConfigured { get; }

    string PixabayApiKey { get; }
    bool PixabayConfigured { get; }

    string FreesoundApiKey { get; }
    bool FreesoundConfigured { get; }

    string JamendoClientId { get; }
    bool JamendoConfigured { get; }

    string CloudflareAiWorkerUrl { get; }
    string CloudflareAiWorkerApiKey { get; }
    bool CloudflareWorkerConfigured { get; }
    string CloudflareAiAccountId { get; }
    string CloudflareAiApiToken { get; }
    string CloudflareAiImageModel { get; }
    bool CloudflareAiConfigured { get; }

    void Update(UpdateAiProvidersConfigRequest request);
}

public sealed class AiStudioRuntimeConfig : IAiStudioRuntimeConfig
{
    private readonly object _lock = new();
    private string _photoroomKey;
    private string _falKey;
    private string _geminiKey;
    private string _geminiModel;
    private string _openAiKey;
    private string _openAiModel;
    private string _elevenLabsKey;
    private string _elevenLabsModelId;
    private string _pixabayApiKey;
    private string _freesoundApiKey;
    private string _jamendoClientId;
    private string _cfWorkerUrl;
    private string _cfWorkerApiKey;
    private string _cfAccountId;
    private string _cfApiToken;
    private string _cfModel;

    public string LocalNeuralEngineUrl { get; }
    public string LocalNeuralDefaultModel { get; }
    public bool LocalNeuralConfigured => !string.IsNullOrWhiteSpace(LocalNeuralEngineUrl);

    public string PhotoroomBaseUrl { get; }
    public string FalAiUpscaleEndpoint { get; }

    public AiStudioRuntimeConfig(IOptions<AiStudioOptions> options)
    {
        var o = options.Value;
        LocalNeuralEngineUrl = o.LocalNeuralEngineUrl?.Trim() ?? string.Empty;
        LocalNeuralDefaultModel = string.IsNullOrWhiteSpace(o.LocalNeuralDefaultModel) ? "birefnet-general-lite" : o.LocalNeuralDefaultModel.Trim();
        _photoroomKey = o.PhotoroomApiKey;
        PhotoroomBaseUrl = o.PhotoroomBaseUrl;
        _falKey = o.FalAiApiKey;
        FalAiUpscaleEndpoint = o.FalAiUpscaleEndpoint;
        _geminiKey = o.GeminiApiKey;
        _geminiModel = string.IsNullOrWhiteSpace(o.GeminiImageModel) ? "gemini-2.5-flash-image" : o.GeminiImageModel;
        _openAiKey = o.OpenAiApiKey?.Trim() ?? string.Empty;
        _openAiModel = string.IsNullOrWhiteSpace(o.OpenAiModel) ? "gpt-4o-mini" : o.OpenAiModel.Trim();
        _elevenLabsKey = o.ElevenLabsApiKey?.Trim() ?? string.Empty;
        _elevenLabsModelId = string.IsNullOrWhiteSpace(o.ElevenLabsModelId) ? "eleven_multilingual_v2" : o.ElevenLabsModelId.Trim();
        _pixabayApiKey = o.PixabayApiKey?.Trim() ?? string.Empty;
        _freesoundApiKey = o.FreesoundApiKey?.Trim() ?? string.Empty;
        _jamendoClientId = o.JamendoClientId?.Trim() ?? string.Empty;
        _cfWorkerUrl = o.CloudflareAiWorkerUrl?.Trim().TrimEnd('/') ?? string.Empty;
        _cfWorkerApiKey = o.CloudflareAiWorkerApiKey?.Trim() ?? string.Empty;
        _cfAccountId = o.CloudflareAiAccountId?.Trim() ?? string.Empty;
        _cfApiToken = o.CloudflareAiApiToken?.Trim() ?? string.Empty;
        _cfModel = string.IsNullOrWhiteSpace(o.CloudflareAiImageModel)
            ? "@cf/black-forest-labs/flux-1-schnell"
            : o.CloudflareAiImageModel.Trim();
    }

    public string PhotoroomApiKey { get { lock (_lock) return _photoroomKey; } }
    public bool PhotoroomConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_photoroomKey); } }

    public string FalAiApiKey { get { lock (_lock) return _falKey; } }
    public bool FalAiConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_falKey); } }

    public string GeminiApiKey { get { lock (_lock) return _geminiKey; } }
    public string GeminiImageModel { get { lock (_lock) return _geminiModel; } }
    public bool GeminiConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_geminiKey); } }

    public string OpenAiApiKey { get { lock (_lock) return _openAiKey; } }
    public string OpenAiModel { get { lock (_lock) return _openAiModel; } }
    public bool OpenAiConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_openAiKey); } }

    public string ElevenLabsApiKey { get { lock (_lock) return _elevenLabsKey; } }
    public string ElevenLabsModelId { get { lock (_lock) return _elevenLabsModelId; } }
    public bool ElevenLabsConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_elevenLabsKey); } }

    public string PixabayApiKey { get { lock (_lock) return _pixabayApiKey; } }
    public bool PixabayConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_pixabayApiKey); } }

    public string FreesoundApiKey { get { lock (_lock) return _freesoundApiKey; } }
    public bool FreesoundConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_freesoundApiKey); } }

    public string JamendoClientId { get { lock (_lock) return _jamendoClientId; } }
    public bool JamendoConfigured { get { lock (_lock) return !string.IsNullOrWhiteSpace(_jamendoClientId); } }

    public string CloudflareAiWorkerUrl { get { lock (_lock) return _cfWorkerUrl; } }
    public string CloudflareAiWorkerApiKey { get { lock (_lock) return _cfWorkerApiKey; } }
    public bool CloudflareWorkerConfigured
    {
        get { lock (_lock) return !string.IsNullOrWhiteSpace(_cfWorkerUrl) && !string.IsNullOrWhiteSpace(_cfWorkerApiKey); }
    }
    public string CloudflareAiAccountId { get { lock (_lock) return _cfAccountId; } }
    public string CloudflareAiApiToken { get { lock (_lock) return _cfApiToken; } }
    public string CloudflareAiImageModel { get { lock (_lock) return _cfModel; } }
    public bool CloudflareAiConfigured
    {
        get
        {
            lock (_lock)
                return (!string.IsNullOrWhiteSpace(_cfWorkerUrl) && !string.IsNullOrWhiteSpace(_cfWorkerApiKey))
                    || (!string.IsNullOrWhiteSpace(_cfAccountId) && !string.IsNullOrWhiteSpace(_cfApiToken));
        }
    }

    public void Update(UpdateAiProvidersConfigRequest request)
    {
        lock (_lock)
        {
            if (request.PhotoroomApiKey is not null)
                _photoroomKey = request.PhotoroomApiKey.Trim();

            if (request.FalAiApiKey is not null)
                _falKey = request.FalAiApiKey.Trim();

            if (request.GeminiApiKey is not null)
                _geminiKey = request.GeminiApiKey.Trim();

            if (!string.IsNullOrWhiteSpace(request.GeminiImageModel))
                _geminiModel = request.GeminiImageModel.Trim();
        }
    }
}
