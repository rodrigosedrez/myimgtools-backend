using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.PlatformPresets;
using Aplication.DTOs.ProcessedImages;
using MediaProcessorApi.Models;
using Microsoft.Extensions.Options;

namespace MediaProcessorApi.Services;

public interface IMainApiMetadataClient
{
    Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsAsync(string bearerToken, string? portalName = null, CancellationToken cancellationToken = default);
    Task<MediaAssetResponse> CreateMediaAssetAsync(string bearerToken, CreateMediaAssetRequest payload, CancellationToken cancellationToken = default);
    Task<ImageProcessingJobResponse> CreateJobAsync(string bearerToken, CreateImageProcessingJobRequest payload, CancellationToken cancellationToken = default);
    Task StartJobAsync(string bearerToken, Guid jobId, CancellationToken cancellationToken = default);
    Task CompleteJobAsync(string bearerToken, Guid jobId, CancellationToken cancellationToken = default);
    Task FailJobAsync(string bearerToken, Guid jobId, string errorMessage, CancellationToken cancellationToken = default);
    Task<ProcessedImageResponse> CreateProcessedImageAsync(string bearerToken, CreateProcessedImageRequest payload, CancellationToken cancellationToken = default);
}

public sealed class MainApiMetadataClient : IMainApiMetadataClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _httpClient;

    public MainApiMetadataClient(HttpClient httpClient, IOptions<MediaProcessorOptions> options)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(options.Value.MainApiBaseUrl.TrimEnd('/') + "/");
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsAsync(
        string bearerToken,
        string? portalName = null,
        CancellationToken cancellationToken = default)
    {
        var url = string.IsNullOrWhiteSpace(portalName)
            ? "api/platform-presets"
            : $"api/platform-presets/portal/{Uri.EscapeDataString(portalName.Trim())}";

        using var req = CreateRequest(HttpMethod.Get, url, bearerToken);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();

        return await res.Content.ReadFromJsonAsync<List<PlatformPresetResponse>>(JsonOptions, cancellationToken) ?? [];
    }

    public async Task<MediaAssetResponse> CreateMediaAssetAsync(
        string bearerToken,
        CreateMediaAssetRequest payload,
        CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "api/media-assets", bearerToken, payload);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<MediaAssetResponse>(JsonOptions, cancellationToken))!;
    }

    public async Task<ImageProcessingJobResponse> CreateJobAsync(
        string bearerToken,
        CreateImageProcessingJobRequest payload,
        CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "api/image-processing-jobs", bearerToken, payload);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<ImageProcessingJobResponse>(JsonOptions, cancellationToken))!;
    }

    public async Task StartJobAsync(string bearerToken, Guid jobId, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Patch, $"api/image-processing-jobs/{jobId}/start", bearerToken);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
    }

    public async Task CompleteJobAsync(string bearerToken, Guid jobId, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Patch, $"api/image-processing-jobs/{jobId}/complete", bearerToken);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
    }

    public async Task FailJobAsync(string bearerToken, Guid jobId, string errorMessage, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Patch, $"api/image-processing-jobs/{jobId}/fail", bearerToken, new FailImageProcessingJobRequest(errorMessage));
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
    }

    public async Task<ProcessedImageResponse> CreateProcessedImageAsync(
        string bearerToken,
        CreateProcessedImageRequest payload,
        CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "api/processed-images", bearerToken, payload);
        using var res = await _httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<ProcessedImageResponse>(JsonOptions, cancellationToken))!;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string bearerToken, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (body is not null)
            req.Content = JsonContent.Create(body, options: JsonOptions);
        return req;
    }
}
