using Domain.Enums;

namespace AiImageStudioApi.Models;

public sealed record UpdateAiProvidersConfigRequest(
    string? PhotoroomApiKey = null,
    string? FalAiApiKey = null,
    string? GeminiApiKey = null,
    string? GeminiImageModel = null);

public sealed record AiEnhancementResult(
    bool Succeeded,
    byte[]? OutputBytes,
    string ContentType,
    string FileExtension,
    ImageFormat Format,
    int Width,
    int Height,
    string ProviderUsed,
    bool IsDevFallback,
    string? Note = null,
    string? ErrorMessage = null);

public sealed record AiOperationResponse(
    string Operation,
    string OriginalFileName,
    long OriginalSizeBytes,
    int SourceWidth,
    int SourceHeight,
    string OutputFileName,
    string StorageKey,
    string DownloadUrl,
    string ContentType,
    ImageFormat Format,
    int OutputWidth,
    int OutputHeight,
    long OutputSizeBytes,
    string ProviderUsed,
    bool IsDevFallback,
    long ElapsedMs,
    Guid? MainApiMediaAssetId,
    Guid? MainApiJobId,
    Guid? MainApiProcessedImageId,
    bool SyncedWithMainApi,
    string? Note,
    string? MainApiSyncWarning);
