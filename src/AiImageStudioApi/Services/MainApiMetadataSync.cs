using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiImageStudioApi.Models;
using Aplication.DTOs.Common;
using Aplication.DTOs.ImageProcessingJobs;
using Aplication.DTOs.MediaAssets;
using Aplication.DTOs.ProcessedImages;
using Domain.Enums;
using Microsoft.Extensions.Options;

namespace AiImageStudioApi.Services;

public interface IMainApiMetadataSync
{
    Task<(Guid? AssetId, Guid? JobId, Guid? ProcessedImageId, string? Warning)> RecordAiResultAsync(
        string bearerToken,
        string originalFileName,
        string sourceKey,
        string sourceContentType,
        long originalSizeBytes,
        int srcWidth,
        int srcHeight,
        string outputFileName,
        string outputKey,
        ImageFormat outputFormat,
        int outWidth,
        int outHeight,
        long outSizeBytes,
        bool isThumbnail = false,
        MediaType sourceMediaType = MediaType.Image,
        CancellationToken ct = default);
}

public sealed class MainApiMetadataSync : IMainApiMetadataSync
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _httpClient;

    public MainApiMetadataSync(HttpClient httpClient, IOptions<AiStudioOptions> options)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(options.Value.MainApiBaseUrl.TrimEnd('/') + "/");
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<(Guid? AssetId, Guid? JobId, Guid? ProcessedImageId, string? Warning)> RecordAiResultAsync(
        string bearerToken,
        string originalFileName,
        string sourceKey,
        string sourceContentType,
        long originalSizeBytes,
        int srcWidth,
        int srcHeight,
        string outputFileName,
        string outputKey,
        ImageFormat outputFormat,
        int outWidth,
        int outHeight,
        long outSizeBytes,
        bool isThumbnail = false,
        MediaType sourceMediaType = MediaType.Image,
        CancellationToken ct = default)
    {
        try
        {
            var asset = await PostAsync<MediaAssetResponse>("api/media-assets", bearerToken, new CreateMediaAssetRequest(
                OriginalFileName: originalFileName,
                StorageKey: sourceKey,
                ContentType: string.IsNullOrWhiteSpace(sourceContentType) ? "image/png" : sourceContentType,
                MediaType: sourceMediaType,
                FileSizeBytes: originalSizeBytes,
                Dimensions: new DimensionsDto(srcWidth, srcHeight)), ct);

            var job = await PostAsync<ImageProcessingJobResponse>("api/image-processing-jobs", bearerToken, new CreateImageProcessingJobRequest(
                MediaAssetId: asset.Id,
                CropMode: CropMode.Smart,
                TargetPortalName: "AI Pro Studio"), ct);

            await PatchAsync($"api/image-processing-jobs/{job.Id}/start", bearerToken, ct);

            var processed = await PostAsync<ProcessedImageResponse>("api/processed-images", bearerToken, new CreateProcessedImageRequest(
                MediaAssetId: asset.Id,
                ProcessingJobId: job.Id,
                Platform: EcommercePlatform.Custom,
                FileName: outputFileName,
                StorageKey: outputKey,
                Format: outputFormat,
                Dimensions: new DimensionsDto(outWidth, outHeight),
                FileSizeBytes: outSizeBytes,
                IsThumbnail: isThumbnail), ct);

            await PatchAsync($"api/image-processing-jobs/{job.Id}/complete", bearerToken, ct);

            return (asset.Id, job.Id, processed.Id, null);
        }
        catch (Exception ex)
        {
            return (null, null, null, $"Imagem gerada, mas falhou ao registrar na MainApi: {ex.Message}");
        }
    }

    private async Task<T> PostAsync<T>(string url, string bearerToken, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var res = await _httpClient.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<T>(JsonOptions, ct))!;
    }

    private async Task PatchAsync(string url, string bearerToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Patch, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var res = await _httpClient.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
    }
}
