using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Aplication.Storage;

public interface IObjectStorageService
{
    bool IsCloudflareR2Active { get; }
    string BucketName { get; }
    string ServiceUrl { get; }
    string ProviderName { get; }

    Task<StoredObjectInfo> SaveAsync(
        string folderPrefix,
        string fileName,
        byte[] bytes,
        string contentType,
        CancellationToken cancellationToken = default);

    Task<(byte[] Bytes, string ContentType)?> ReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    string? GetPresignedDownloadUrl(
        string storageKey,
        string? downloadFileName = null,
        TimeSpan? expiresIn = null);
}

public sealed class CloudflareR2StorageService : IObjectStorageService
{
    private readonly HttpClient _httpClient;
    private readonly CloudflareR2Options _options;
    private readonly string _localRoot;

    public CloudflareR2StorageService(HttpClient httpClient, CloudflareR2Options options)
    {
        _httpClient = httpClient;
        _options = options;
        _localRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(options.LocalFallbackPath) ? "storage" : options.LocalFallbackPath);
        Directory.CreateDirectory(_localRoot);
    }

    public bool IsCloudflareR2Active => _options.IsR2Configured;
    public string BucketName => _options.BucketName;
    public string ServiceUrl => _options.ServiceUrl;
    public string ProviderName => _options.IsR2Configured
        ? $"Cloudflare R2 ({_options.BucketName})"
        : $"LocalDisk (R2 '{_options.BucketName}' pronto — configure R2_ACCESS_KEY_ID e R2_SECRET_ACCESS_KEY)";

    public async Task<StoredObjectInfo> SaveAsync(
        string folderPrefix,
        string fileName,
        byte[] bytes,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        var safeFile = Path.GetFileName(fileName);
        var cleanPrefix = string.IsNullOrWhiteSpace(folderPrefix)
            ? DateTime.UtcNow.ToString("yyyyMMdd")
            : $"{folderPrefix.Trim('/')}/{DateTime.UtcNow:yyyyMMdd}";
        var storageKey = $"{cleanPrefix}/{Guid.NewGuid():N}_{safeFile}";

        if (_options.IsR2Configured)
        {
            await PutObjectToR2Async(storageKey, bytes, contentType, cancellationToken);
            return new StoredObjectInfo(
                storageKey,
                _options.BucketName,
                $"Cloudflare R2 ({_options.BucketName})",
                StoredInCloudflareR2: true,
                bytes.Length);
        }

        // Fallback local quando as chaves R2 ainda não foram informadas
        var fullPath = Path.Combine(_localRoot, storageKey.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);

        return new StoredObjectInfo(
            storageKey,
            _options.BucketName,
            ProviderName,
            StoredInCloudflareR2: false,
            bytes.Length);
    }

    public async Task<(byte[] Bytes, string ContentType)?> ReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageKey))
            return null;

        if (_options.IsR2Configured)
        {
            var r2Result = await GetObjectFromR2Async(storageKey, cancellationToken);
            if (r2Result is not null)
                return r2Result;
        }

        var combined = Path.GetFullPath(Path.Combine(_localRoot, storageKey.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(_localRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(combined))
            return null;

        var bytes = await File.ReadAllBytesAsync(combined, cancellationToken);
        return (bytes, GuessContentType(storageKey));
    }

    public string? GetPresignedDownloadUrl(
        string storageKey,
        string? downloadFileName = null,
        TimeSpan? expiresIn = null)
    {
        if (!_options.IsR2Configured || string.IsNullOrWhiteSpace(storageKey))
            return null;

        var utcNow = DateTime.UtcNow;
        var baseUri = new Uri(_options.ServiceUrl.TrimEnd('/'));
        var encodedSegments = storageKey.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var canonicalUri = $"/{Uri.EscapeDataString(_options.BucketName)}/{string.Join('/', encodedSegments)}";

        var amzDate = utcNow.ToString("yyyyMMddTHHmmssZ");
        var dateStamp = utcNow.ToString("yyyyMMdd");
        var region = string.IsNullOrWhiteSpace(_options.Region) ? "auto" : _options.Region.Trim();
        var host = baseUri.Authority;
        var expiresSeconds = Math.Clamp((int)(expiresIn ?? TimeSpan.FromMinutes(10)).TotalSeconds, 60, 3600);
        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";

        var queryParams = new List<(string Key, string Value)>
        {
            ("X-Amz-Algorithm", "AWS4-HMAC-SHA256"),
            ("X-Amz-Credential", $"{_options.AccessKeyId}/{credentialScope}"),
            ("X-Amz-Date", amzDate),
            ("X-Amz-Expires", expiresSeconds.ToString()),
            ("X-Amz-SignedHeaders", "host")
        };

        if (!string.IsNullOrWhiteSpace(downloadFileName))
        {
            var safeName = Path.GetFileName(downloadFileName)
                .Replace("\"", string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty);
            if (!string.IsNullOrWhiteSpace(safeName))
            {
                queryParams.Add(("response-content-disposition", $"attachment; filename=\"{safeName}\""));
            }
        }

        var canonicalQueryString = string.Join('&', queryParams
            .Select(p => (Key: Uri.EscapeDataString(p.Key), Value: Uri.EscapeDataString(p.Value)))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={p.Value}"));

        var canonicalHeaders = $"host:{host}\n";
        const string signedHeaders = "host";
        const string payloadHash = "UNSIGNED-PAYLOAD";

        var canonicalRequest = string.Join('\n',
            "GET",
            canonicalUri,
            canonicalQueryString,
            canonicalHeaders,
            signedHeaders,
            payloadHash);

        var stringToSign = string.Join('\n',
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));

        var signingKey = DeriveSigningKey(_options.SecretAccessKey, dateStamp, region, "s3");
        var signature = ToHex(HmacSha256(signingKey, stringToSign));

        return $"{baseUri.Scheme}://{host}{canonicalUri}?{canonicalQueryString}&X-Amz-Signature={signature}";
    }

    private async Task PutObjectToR2Async(string key, byte[] payload, string contentType, CancellationToken ct)
    {
        var payloadHash = ToHex(SHA256.HashData(payload));
        using var req = BuildSignedS3Request(HttpMethod.Put, key, payloadHash, DateTime.UtcNow);
        req.Content = new ByteArrayContent(payload);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);

        using var res = await _httpClient.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Falha ao enviar objeto '{key}' para Cloudflare R2 (HTTP {(int)res.StatusCode}): {err}");
        }
    }

    private async Task<(byte[] Bytes, string ContentType)?> GetObjectFromR2Async(string key, CancellationToken ct)
    {
        var emptyHash = ToHex(SHA256.HashData([]));
        using var req = BuildSignedS3Request(HttpMethod.Get, key, emptyHash, DateTime.UtcNow);

        using var res = await _httpClient.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            return null;

        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        var mime = res.Content.Headers.ContentType?.MediaType ?? GuessContentType(key);
        return (bytes, mime);
    }

    internal HttpRequestMessage BuildSignedS3Request(HttpMethod method, string key, string payloadHashHex, DateTime utcNow)
    {
        var baseUri = new Uri(_options.ServiceUrl.TrimEnd('/'));
        var encodedSegments = key.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var canonicalUri = $"/{Uri.EscapeDataString(_options.BucketName)}/{string.Join('/', encodedSegments)}";
        var fullUri = new Uri($"{baseUri.Scheme}://{baseUri.Authority}{canonicalUri}");

        var amzDate = utcNow.ToString("yyyyMMddTHHmmssZ");
        var dateStamp = utcNow.ToString("yyyyMMdd");
        var region = string.IsNullOrWhiteSpace(_options.Region) ? "auto" : _options.Region.Trim();
        var host = baseUri.Authority;

        var canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHashHex}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";

        var canonicalRequest = string.Join('\n',
            method.Method,
            canonicalUri,
            string.Empty,
            canonicalHeaders,
            signedHeaders,
            payloadHashHex);

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign = string.Join('\n',
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));

        var signingKey = DeriveSigningKey(_options.SecretAccessKey, dateStamp, region, "s3");
        var signature = ToHex(HmacSha256(signingKey, stringToSign));

        var authorization = $"AWS4-HMAC-SHA256 Credential={_options.AccessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

        var request = new HttpRequestMessage(method, fullUri);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHashHex);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return request;
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static string GuessContentType(string key) => Path.GetExtension(key).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".zip" => "application/zip",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".m4a" => "audio/mp4",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        _ => "application/octet-stream"
    };
}
