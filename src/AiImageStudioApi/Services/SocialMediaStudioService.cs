using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aplication.Storage;

namespace AiImageStudioApi.Services;

public sealed record SocialTtsRequest(
    string Text,
    string VoiceProfile = "",
    string Locale = "pt-BR",
    double Speed = 1.0);

public sealed record SocialNarratorVoiceInfo(
    string VoiceId,
    string Name,
    string Gender,
    string UseCase,
    string Accent,
    string Description,
    string PreviewUrl);

public sealed record SocialNarratorCatalogResponse(
    bool ElevenLabsConfigured,
    IReadOnlyList<SocialNarratorVoiceInfo> Voices);

public sealed record SocialAudioAssetResponse(
    string StorageKey,
    string DownloadUrl,
    string FileName,
    string ContentType,
    double DurationSeconds,
    long SizeBytes,
    string ProviderUsed,
    long ElapsedMs);

public sealed record FreeMusicTrackInfo(
    string Id,
    string TitlePt,
    string TitleEn,
    string TitleEs,
    string Mood,
    int Bpm,
    int DefaultDurationSeconds);

public sealed record SocialGenerateVideoRequest(
    string Prompt,
    int Width = 1080,
    int Height = 1920,
    int DurationSeconds = 5,
    string QualityTier = "draft");

public sealed record SocialVideoAssetResponse(
    string StorageKey,
    string DownloadUrl,
    string FileName,
    string ContentType,
    int Width,
    int Height,
    double DurationSeconds,
    long SizeBytes,
    string ProviderUsed,
    long ElapsedMs);

public sealed record SocialAudioTrackSpec(
    double StartSec = 0,
    double TrimStartSec = 0,
    double TrimEndSec = 0,
    double Volume = 1.0,
    double Speed = 1.0,
    double FadeInSec = 0,
    double FadeOutSec = 0,
    bool Muted = false);

public sealed record SocialVideoTrackSpec(
    double StartSec = 0,
    double TrimStartSec = 0,
    double TrimEndSec = 0,
    double Volume = 1.0,
    double Speed = 1.0,
    bool Muted = false,
    bool Loop = true);

public sealed record ExternalFreeMusicTrack(
    string Id,
    string Title,
    string Artist,
    string Provider,
    string License,
    double DurationSeconds,
    string PreviewUrl,
    string DownloadUrl,
    string Mood);

public sealed record FreeMusicSearchResponse(
    bool FreesoundConfigured,
    bool JamendoConfigured,
    string ProviderUsed,
    IReadOnlyList<ExternalFreeMusicTrack> Tracks);

public sealed record ImportExternalMusicRequest(
    string Title,
    string AudioUrl,
    string? Provider = null,
    int MaxDurationSeconds = 60);

public interface ISocialMediaStudioService
{
    Task<SocialNarratorCatalogResponse> GetNarratorVoicesAsync(CancellationToken ct = default);
    Task<byte[]?> GetLocalizedSampleDemoMp3Async(string locale, CancellationToken ct = default);
    Task<byte[]?> GetLocalizedVoicePreviewMp3Async(string voiceId, string locale, CancellationToken ct = default);
    IReadOnlyList<FreeMusicTrackInfo> GetFreeMusicCatalog();
    Task<FreeMusicSearchResponse> SearchFreeMusicAsync(string? provider, string? query, string? category, CancellationToken ct = default);
    Task<SocialAudioAssetResponse> ImportExternalFreeMusicAsync(ImportExternalMusicRequest request, CancellationToken ct = default);
    Task<SocialAudioAssetResponse> GenerateTtsAsync(SocialTtsRequest request, CancellationToken ct = default);
    Task<SocialAudioAssetResponse> TransformVoiceAsync(byte[] audioBytes, string fileName, string targetVoice, CancellationToken ct = default);
    Task<SocialAudioAssetResponse> GenerateFreeMusicTrackAsync(string trackId, int durationSeconds, CancellationToken ct = default);
    Task<SocialVideoAssetResponse> GenerateShortVideoAsync(SocialGenerateVideoRequest request, CancellationToken ct = default);
    Task<SocialVideoAssetResponse> ComposePostVideoAsync(
        byte[]? canvasPngBytes,
        byte[]? videoBytes,
        string? videoFileName,
        SocialVideoTrackSpec? videoSpec,
        IReadOnlyList<(byte[] Bytes, string FileName, SocialAudioTrackSpec Spec)> audioTracks,
        int width,
        int height,
        double totalDurationSeconds,
        CancellationToken ct = default);
}

public sealed class SocialMediaStudioService : ISocialMediaStudioService
{
    private readonly HttpClient _http;
    private readonly IAiStudioRuntimeConfig _config;
    private readonly IObjectStorageService _storage;
    private readonly ICloudflareWorkersAiImageService? _cloudflareAi;

    private static readonly IReadOnlyList<FreeMusicTrackInfo> FreeCatalog =
    [
        new("lofi-chill", "Lo-Fi Chill Suave", "Soft Lo-Fi Chill", "Lo-Fi Chill Suave", "chill", 82, 15),
        new("upbeat-pop", "Pop Energético", "Upbeat Pop Energy", "Pop Energético", "energy", 118, 15),
        new("cinematic-pulse", "Pulso Cinematográfico", "Cinematic Pulse", "Pulso Cinematográfico", "epic", 96, 15),
        new("corporate-focus", "Corporativo Moderno", "Modern Corporate", "Corporativo Moderno", "business", 110, 15),
        new("warm-acoustic", "Acústico Aconchegante", "Warm Acoustic", "Acústico Cálido", "warm", 90, 15),
        new("tech-electro", "Eletrônica Tech", "Tech Electro", "Electrónica Tech", "tech", 124, 15)
    ];

    public SocialMediaStudioService(
        HttpClient http,
        IAiStudioRuntimeConfig config,
        IObjectStorageService storage,
        ICloudflareWorkersAiImageService? cloudflareAi = null)
    {
        _http = http;
        _config = config;
        _storage = storage;
        _cloudflareAi = cloudflareAi;
    }

    private static readonly object _voicesCacheLock = new();
    private static IReadOnlyList<SocialNarratorVoiceInfo>? _cachedVoices;
    private static DateTime _cachedVoicesAtUtc = DateTime.MinValue;
    private static string _cachedVoicesKeyHash = string.Empty;

    public IReadOnlyList<FreeMusicTrackInfo> GetFreeMusicCatalog() => FreeCatalog;

    public async Task<SocialNarratorCatalogResponse> GetNarratorVoicesAsync(CancellationToken ct = default)
    {
        var keyFingerprint = _config.ElevenLabsConfigured
            ? _config.ElevenLabsApiKey[^Math.Min(6, _config.ElevenLabsApiKey.Length)..]
            : "public";

        lock (_voicesCacheLock)
        {
            if (_cachedVoices is { Count: > 0 }
                && string.Equals(_cachedVoicesKeyHash, keyFingerprint, StringComparison.Ordinal)
                && (DateTime.UtcNow - _cachedVoicesAtUtc) < TimeSpan.FromMinutes(30))
            {
                return new SocialNarratorCatalogResponse(_config.ElevenLabsConfigured, _cachedVoices);
            }
        }

        var list = await FetchOfficialElevenLabsVoicesAsync(ct);
        if (list.Count > 0)
        {
            lock (_voicesCacheLock)
            {
                _cachedVoices = list;
                _cachedVoicesAtUtc = DateTime.UtcNow;
                _cachedVoicesKeyHash = keyFingerprint;
            }
        }

        return new SocialNarratorCatalogResponse(_config.ElevenLabsConfigured, list);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _localizedDemoCache = new();

    public async Task<byte[]?> GetLocalizedSampleDemoMp3Async(string locale, CancellationToken ct = default)
    {
        var loc = (locale ?? "pt-BR").Trim().ToLowerInvariant();
        var langKey = loc.StartsWith("en") ? "en-us" : loc.StartsWith("es") ? "es-419" : "pt-br";
        if (_localizedDemoCache.TryGetValue(langKey, out var cached) && cached.Length > 256)
            return cached;

        var cacheDir = Path.Combine(Path.GetTempPath(), "myimgtools_demo_cache");
        Directory.CreateDirectory(cacheDir);
        var cacheFile = Path.Combine(cacheDir, $"elevenlabs_demo_{langKey}.mp3");
        if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length > 256)
        {
            var diskBytes = await File.ReadAllBytesAsync(cacheFile, ct);
            _localizedDemoCache[langKey] = diskBytes;
            return diskBytes;
        }

        if (!_config.ElevenLabsConfigured)
            return null;

        var sampleText = langKey switch
        {
            "en-us" => "Hi! This is a real studio narration sample created with AI inside MyImgTools.",
            "es-419" => "¡Hola! Esta es una muestra real de narración profesional creada con inteligencia artificial en MyImgTools.",
            _ => "Olá! Este é um exemplo real de narração profissional criada com inteligência artificial no MyImgTools."
        };

        // Sarah (EXAVITQu4vr4xnSDxMaL) — voz oficial expressiva e natural nos 3 idiomas
        var generated = await TryGenerateDirectElevenLabsTtsAsync(sampleText, "EXAVITQu4vr4xnSDxMaL", 1.0, ct);
        if (generated is null) return null;

        _localizedDemoCache[langKey] = generated.Value.Bytes;
        try { await File.WriteAllBytesAsync(cacheFile, generated.Value.Bytes, ct); } catch { }
        return generated.Value.Bytes;
    }

    public async Task<byte[]?> GetLocalizedVoicePreviewMp3Async(string voiceId, string locale, CancellationToken ct = default)
    {
        var safeVoiceId = new string((voiceId ?? string.Empty).Trim().Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrWhiteSpace(safeVoiceId) || safeVoiceId.Length > 64)
            return null;

        var loc = (locale ?? "pt-BR").Trim().ToLowerInvariant();
        var langKey = loc.StartsWith("en") ? "en-us" : loc.StartsWith("es") ? "es-419" : "pt-br";
        var cacheKey = $"voice_{safeVoiceId}_{langKey}";

        if (_localizedDemoCache.TryGetValue(cacheKey, out var cached) && cached.Length > 256)
            return cached;

        var cacheDir = Path.Combine(Path.GetTempPath(), "myimgtools_demo_cache");
        Directory.CreateDirectory(cacheDir);
        var cacheFile = Path.Combine(cacheDir, $"{cacheKey}.mp3");
        if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length > 256)
        {
            var diskBytes = await File.ReadAllBytesAsync(cacheFile, ct);
            _localizedDemoCache[cacheKey] = diskBytes;
            return diskBytes;
        }

        if (!_config.ElevenLabsConfigured)
            return null;

        var sampleText = langKey switch
        {
            "en-us" => "Hi! This is a real sample of my voice in English.",
            "es-419" => "¡Hola! Esta es una muestra real de mi voz en español.",
            _ => "Olá! Esta é uma amostra real da minha voz em português."
        };

        var generated = await TryGenerateDirectElevenLabsTtsAsync(sampleText, safeVoiceId, 1.0, ct);
        if (generated is null || generated.Value.Bytes.Length <= 256)
            return null;

        _localizedDemoCache[cacheKey] = generated.Value.Bytes;
        try { await File.WriteAllBytesAsync(cacheFile, generated.Value.Bytes, ct); } catch { }
        return generated.Value.Bytes;
    }

    public async Task<SocialAudioAssetResponse> GenerateTtsAsync(SocialTtsRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var text = (request.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Informe o texto para gerar a narração.");
        if (text.Length > 1500)
            text = text[..1500];

        if (!_config.ElevenLabsConfigured)
            throw new InvalidOperationException("O serviço de narração humana ainda não está ativado. Configure a chave da ElevenLabs para gerar áudios.");

        var voiceId = await ResolveValidatedElevenLabsVoiceIdAsync(request.VoiceProfile, ct);
        var speed = Math.Clamp(request.Speed, 0.7, 1.2);

        var directEl = await TryGenerateDirectElevenLabsTtsAsync(text, voiceId, speed, ct);
        if (directEl is null)
            throw new InvalidOperationException("Não foi possível gerar a narração com o narrador selecionado. Verifique o saldo ou a chave da ElevenLabs.");

        var audioBytes = directEl.Value.Bytes;
        var contentType = directEl.Value.ContentType;
        var estDuration = Math.Clamp(Math.Round(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / (2.4 * speed), 1), 2.0, 60.0);
        var actualDuration = await ProbeMediaDurationAsync(audioBytes, ".mp3", estDuration, ct);
        var fileName = $"social_narrator_{DateTime.UtcNow:HHmmss}.mp3";
        var stored = await _storage.SaveAsync("ai/social-audio", fileName, audioBytes, contentType, ct);

        sw.Stop();
        return new SocialAudioAssetResponse(
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            FileName: fileName,
            ContentType: contentType,
            DurationSeconds: Math.Round(actualDuration, 2),
            SizeBytes: audioBytes.Length,
            ProviderUsed: "ElevenLabs Official (Multilingual v2)",
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    public async Task<SocialAudioAssetResponse> TransformVoiceAsync(byte[] audioBytes, string fileName, string targetVoice, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (audioBytes is null || audioBytes.Length == 0)
            throw new ArgumentException("Envie um arquivo de áudio válido.");

        if (!_config.ElevenLabsConfigured)
            throw new InvalidOperationException("O serviço de alteração de narrador ainda não está ativado. Configure a chave da ElevenLabs.");

        var voiceId = await ResolveValidatedElevenLabsVoiceIdAsync(targetVoice, ct);
        var stsBytes = await TryTransformVoiceElevenLabsStsAsync(audioBytes, fileName, voiceId, ct);
        if (stsBytes is not { Length: > 256 })
            throw new InvalidOperationException("Não foi possível alterar o narrador deste áudio. Verifique o saldo ou a chave da ElevenLabs.");

        var stsDur = await ProbeMediaDurationAsync(stsBytes, ".mp3", 5.0, ct);
        var stsName = $"narrator_sts_{DateTime.UtcNow:HHmmss}.mp3";
        var stsStored = await _storage.SaveAsync("ai/social-audio", stsName, stsBytes, "audio/mpeg", ct);

        sw.Stop();
        return new SocialAudioAssetResponse(
            StorageKey: stsStored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stsStored.StorageKey}",
            FileName: stsName,
            ContentType: "audio/mpeg",
            DurationSeconds: Math.Round(stsDur, 2),
            SizeBytes: stsBytes.Length,
            ProviderUsed: "ElevenLabs Speech-to-Speech",
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    public async Task<SocialAudioAssetResponse> GenerateFreeMusicTrackAsync(string trackId, int durationSeconds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var dur = Math.Clamp(durationSeconds, 5, 60);
        var safeId = (trackId ?? "lofi-chill").Trim().ToLowerInvariant();
        var workDir = CreateTempWorkDir();
        try
        {
            var outPath = Path.Combine(workDir, $"{safeId}.mp3");
            // Síntese musical estéreo harmônica livre de direitos autorais (CC0 / $0.0000)
            var expr = safeId switch
            {
                "upbeat-pop" => "0.18*sin(2*PI*261.63*t)*abs(sin(PI*2*t))+0.14*sin(2*PI*329.63*t)+0.12*sin(2*PI*392.00*t)*abs(cos(PI*4*t))+0.10*sin(2*PI*130.81*t)*exp(-4*mod(t,0.5))",
                "cinematic-pulse" => "0.22*sin(2*PI*110*t)*(0.6+0.4*sin(2*PI*0.5*t))+0.14*sin(2*PI*164.81*t)+0.10*sin(2*PI*220*t)*abs(sin(PI*1.6*t))+0.08*sin(2*PI*329.63*t)",
                "corporate-focus" => "0.16*sin(2*PI*293.66*t)*abs(sin(PI*1.8*t))+0.13*sin(2*PI*369.99*t)+0.12*sin(2*PI*440*t)*(0.5+0.5*cos(PI*3.6*t))+0.10*sin(2*PI*146.83*t)",
                "warm-acoustic" => "0.18*sin(2*PI*220*t)*exp(-1.5*mod(t,1.33))+0.14*sin(2*PI*277.18*t)*exp(-1.8*mod(t+0.33,1.33))+0.12*sin(2*PI*329.63*t)*exp(-1.5*mod(t+0.66,1.33))",
                "tech-electro" => "0.18*sin(2*PI*146.83*t)*exp(-6*mod(t,0.48))+0.14*sin(2*PI*293.66*t)*lt(mod(t,0.24),0.12)+0.10*sin(2*PI*587.33*t)*abs(sin(PI*2.06*t))",
                _ => "0.17*sin(2*PI*196*t)*(0.7+0.3*sin(2*PI*0.35*t))+0.13*sin(2*PI*246.94*t)+0.11*sin(2*PI*293.66*t)+0.09*sin(2*PI*98*t)*exp(-3*mod(t,0.73))"
            };

            var fadeOutStart = Math.Max(0.5, dur - 1.5).ToString("0.##", CultureInfo.InvariantCulture);
            var durStr = dur.ToString(CultureInfo.InvariantCulture);
            var args = $"-y -f lavfi -i \"aevalsrc='{expr}|{expr}':s=44100:d={durStr}\" -af \"lowpass=f=3600,aecho=0.8:0.75:40:0.25,afade=t=in:st=0:d=0.8,afade=t=out:st={fadeOutStart}:d=1.4\" -b:a 160k \"{outPath}\"";

            var ok = await RunFfmpegAsync(args, ct);
            if (!ok || !File.Exists(outPath))
                throw new InvalidOperationException("Não foi possível preparar a música gratuita.");

            var bytes = await File.ReadAllBytesAsync(outPath, ct);
            var outName = $"music_{safeId}_{dur}s.mp3";
            var stored = await _storage.SaveAsync("ai/social-music", outName, bytes, "audio/mpeg", ct);

            sw.Stop();
            return new SocialAudioAssetResponse(
                StorageKey: stored.StorageKey,
                DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
                FileName: outName,
                ContentType: "audio/mpeg",
                DurationSeconds: dur,
                SizeBytes: bytes.Length,
                ProviderUsed: "Biblioteca Free Royalty-Free",
                ElapsedMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    public async Task<FreeMusicSearchResponse> SearchFreeMusicAsync(
        string? provider,
        string? query,
        string? category,
        CancellationToken ct = default)
    {
        var prov = (provider ?? "auto").Trim().ToLowerInvariant();
        var q = (query ?? string.Empty).Trim();
        var cat = (category ?? string.Empty).Trim();
        var effectiveQuery = !string.IsNullOrWhiteSpace(q) ? q : cat;

        var results = new List<ExternalFreeMusicTrack>();
        var usedProviders = new List<string>();

        var wantFreesound = prov is "freesound" or "auto" or "all";
        var wantJamendo = prov is "jamendo" or "auto" or "all";

        if (wantFreesound && _config.FreesoundConfigured)
        {
            var fsQuery = string.IsNullOrWhiteSpace(effectiveQuery) ? "music" : effectiveQuery;
            var fs = await QueryFreesoundCc0Async(fsQuery, ct);
            if (fs.Count > 0)
            {
                results.AddRange(fs);
                usedProviders.Add("Freesound (CC0)");
            }
        }

        if (wantJamendo && _config.JamendoConfigured)
        {
            var jm = await QueryJamendoAsync(effectiveQuery, ct);
            if (jm.Count > 0)
            {
                results.AddRange(jm);
                usedProviders.Add("Jamendo");
            }
        }

        return new FreeMusicSearchResponse(
            FreesoundConfigured: _config.FreesoundConfigured,
            JamendoConfigured: _config.JamendoConfigured,
            ProviderUsed: usedProviders.Count > 0 ? string.Join(" + ", usedProviders) : "none",
            Tracks: results);
    }

    private async Task<List<ExternalFreeMusicTrack>> QueryFreesoundCc0Async(string query, CancellationToken ct)
    {
        var list = new List<ExternalFreeMusicTrack>();
        try
        {
            // Filtro estrito CC0 (Domínio Público — 100% liberado para uso comercial sem atribuição)
            var filter = Uri.EscapeDataString("license:\"Creative Commons 0\" duration:[6 TO 300]");
            var encodedQ = Uri.EscapeDataString(query);
            var url = $"https://freesound.org/apiv2/search/text/?query={encodedQ}&filter={filter}&fields=id,name,username,duration,license,previews&page_size=15&token={Uri.EscapeDataString(_config.FreesoundApiKey)}";

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return list;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N")[..8];
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "Track CC0" : "Track CC0";
                var artist = item.TryGetProperty("username", out var uEl) ? uEl.GetString() ?? "Freesound" : "Freesound";
                var dur = item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? Math.Round(dv, 1) : 15;

                string? preview = null;
                if (item.TryGetProperty("previews", out var prevEl) && prevEl.ValueKind == JsonValueKind.Object)
                {
                    if (prevEl.TryGetProperty("preview-hq-mp3", out var hq)) preview = hq.GetString();
                    if (string.IsNullOrWhiteSpace(preview) && prevEl.TryGetProperty("preview-lq-mp3", out var lq)) preview = lq.GetString();
                }

                if (string.IsNullOrWhiteSpace(preview)) continue;

                list.Add(new ExternalFreeMusicTrack(
                    Id: $"fs_{id}",
                    Title: CleanMusicTitle(name),
                    Artist: artist,
                    Provider: "freesound",
                    License: "CC0 (Domínio Público)",
                    DurationSeconds: dur,
                    PreviewUrl: preview,
                    DownloadUrl: preview,
                    Mood: "CC0"));
            }
        }
        catch
        {
            // Mantém resiliência se a API externa oscilar
        }
        return list;
    }

    private async Task<List<ExternalFreeMusicTrack>> QueryJamendoAsync(string query, CancellationToken ct)
    {
        var list = new List<ExternalFreeMusicTrack>();
        try
        {
            var searchParam = string.IsNullOrWhiteSpace(query)
                ? string.Empty
                : $"&search={Uri.EscapeDataString(query)}";
            var url = $"https://api.jamendo.com/v3.0/tracks/?client_id={Uri.EscapeDataString(_config.JamendoClientId)}&format=json&limit=15&audioformat=mp32&audiodownload_allowed=true{searchParam}&order=popularity_total";

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return list;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N")[..8];
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "Jamendo Track" : "Jamendo Track";
                var artist = item.TryGetProperty("artist_name", out var aEl) ? aEl.GetString() ?? "Jamendo" : "Jamendo";
                var dur = item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? Math.Round(dv, 1) : 60;
                var audio = item.TryGetProperty("audio", out var auEl) ? auEl.GetString() : null;
                var download = item.TryGetProperty("audiodownload", out var dlEl) ? dlEl.GetString() : null;
                var finalUrl = !string.IsNullOrWhiteSpace(audio) ? audio : download;

                if (string.IsNullOrWhiteSpace(finalUrl)) continue;

                list.Add(new ExternalFreeMusicTrack(
                    Id: $"jm_{id}",
                    Title: CleanMusicTitle(name),
                    Artist: artist,
                    Provider: "jamendo",
                    License: "Creative Commons (Jamendo)",
                    DurationSeconds: dur,
                    PreviewUrl: finalUrl,
                    DownloadUrl: !string.IsNullOrWhiteSpace(download) ? download : finalUrl,
                    Mood: "Indie"));
            }
        }
        catch
        {
            // Mantém resiliência se a API externa oscilar
        }
        return list;
    }

    public async Task<SocialAudioAssetResponse> ImportExternalFreeMusicAsync(ImportExternalMusicRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(request.AudioUrl) || !Uri.TryCreate(request.AudioUrl.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException("URL de áudio inválida.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Apenas URLs HTTPS confiáveis são permitidas.");

        var host = uri.Host.ToLowerInvariant();
        var allowed = host == "freesound.org"
            || host.EndsWith(".freesound.org", StringComparison.Ordinal)
            || host == "jamendo.com"
            || host.EndsWith(".jamendo.com", StringComparison.Ordinal);

        if (!allowed)
            throw new ArgumentException("Provedor de áudio não autorizado.");

        var rawBytes = await _http.GetByteArrayAsync(uri, ct);
        if (rawBytes.Length == 0)
            throw new InvalidOperationException("Não foi possível baixar a faixa de áudio.");

        var maxDur = Math.Clamp(request.MaxDurationSeconds <= 0 ? 60 : request.MaxDurationSeconds, 5, 90);
        var workDir = CreateTempWorkDir();
        try
        {
            var inPath = Path.Combine(workDir, "in.mp3");
            var outPath = Path.Combine(workDir, "out.mp3");
            await File.WriteAllBytesAsync(inPath, rawBytes, ct);

            // Normaliza e limita a duração máxima ao projeto (evita arquivos gigantes de 4+ minutos)
            var trimArgs = $"-y -i \"{inPath}\" -t {maxDur.ToString(CultureInfo.InvariantCulture)} -acodec libmp3lame -b:a 160k \"{outPath}\"";
            var ok = await RunFfmpegAsync(trimArgs, ct);
            var finalBytes = ok && File.Exists(outPath) ? await File.ReadAllBytesAsync(outPath, ct) : rawBytes;
            var probedDur = await ProbeMediaDurationAsync(finalBytes, ".mp3", Math.Min(maxDur, 30), ct);
            if (probedDur <= 0.5) probedDur = Math.Min(maxDur, 30);

            var safeTitle = new string((request.Title ?? "music").Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-').Take(28).ToArray());
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "music";
            var outName = $"free_{safeTitle}_{Guid.NewGuid().ToString("N")[..6]}.mp3";
            var stored = await _storage.SaveAsync("ai/social-music", outName, finalBytes, "audio/mpeg", ct);

            sw.Stop();
            return new SocialAudioAssetResponse(
                StorageKey: stored.StorageKey,
                DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
                FileName: outName,
                ContentType: "audio/mpeg",
                DurationSeconds: Math.Round(probedDur, 1),
                SizeBytes: finalBytes.Length,
                ProviderUsed: request.Provider ?? "Biblioteca Free",
                ElapsedMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private static string CleanMusicTitle(string raw)
    {
        var s = raw.Trim();
        foreach (var ext in new[] { ".wav", ".mp3", ".ogg", ".flac", ".aiff", ".aif" })
        {
            if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                s = s[..^ext.Length];
        }
        s = s.Replace('_', ' ').Trim();
        return s.Length > 52 ? s[..52].Trim() + "…" : s;
    }

    public async Task<SocialVideoAssetResponse> GenerateShortVideoAsync(SocialGenerateVideoRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var prompt = (request.Prompt ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Descreva o vídeo desejado.");

        var width = EnsureEven(Math.Clamp(request.Width, 480, 1920));
        var height = EnsureEven(Math.Clamp(request.Height, 480, 1920));
        var dur = Math.Clamp(request.DurationSeconds, 3, 15);
        var isPro = string.Equals(request.QualityTier, "pro", StringComparison.OrdinalIgnoreCase);

        byte[]? mp4Bytes = null;
        string providerUsed = "Vídeo IA (Movimento Cinematográfico)";

        // 1. Modo Pro com FAL_API_KEY ativa -> Kling 1.6 Cinema -> MiniMax Video-01 -> LTX-Video
        if (_config.FalAiConfigured)
        {
            var falVid = await TryGenerateFalPremiumVideoAsync(prompt, width, height, dur, ct);
            if (falVid is not null)
            {
                mp4Bytes = falVid.Value.Bytes;
                providerUsed = falVid.Value.Provider;
            }
        }

        // 2. Motor Multi-Cenas com IA (3 enquadramentos gerados em paralelo + movimento de câmera dinâmico + transições xfade em 30fps)
        if (mp4Bytes is null)
        {
            var scenes = new List<byte[]>();
            if (_cloudflareAi is { IsConfigured: true })
            {
                var scenePrompts = new[]
                {
                    $"{prompt}, wide establishing cinematic shot, dramatic lighting, vibrant colors, ultra sharp, no text, no watermark",
                    $"{prompt}, dynamic medium close-up angle, rich depth of field, cinematic lighting, vibrant colors, no text, no watermark",
                    $"{prompt}, dramatic hero finale angle, golden atmospheric light, bokeh, ultra detailed, no text, no watermark"
                };
                var steps = isPro ? 8 : 4;
                var tasks = scenePrompts.Select(p => _cloudflareAi.GenerateImageAsync(p, steps: steps, ct)).ToArray();
                var results = await Task.WhenAll(tasks);
                foreach (var r in results)
                {
                    if (r.Succeeded && r.ImageBytes is { Length: > 0 })
                        scenes.Add(r.ImageBytes);
                }
                providerUsed = scenes.Count > 0 ? "Vídeo IA Multi-Cenas Cinematográfico" : "Estúdio Local + Movimento";
            }

            if (scenes.Count == 0)
            {
                scenes.Add(ThumbnailLayerPlannerService.RenderProceduralBackground(width, height, "neon", "#4F46E5", "#06B6D4"));
                providerUsed = "Estúdio Local + Movimento";
            }

            mp4Bytes = await AnimateMultiSceneToMp4Async(scenes, width, height, dur, ct);
        }

        var actualDur = await ProbeMediaDurationAsync(mp4Bytes, ".mp4", dur, ct);
        var outName = $"social_video_{width}x{height}_{DateTime.UtcNow:HHmmss}.mp4";
        var stored = await _storage.SaveAsync("ai/social-videos", outName, mp4Bytes, "video/mp4", ct);

        sw.Stop();
        return new SocialVideoAssetResponse(
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            FileName: outName,
            ContentType: "video/mp4",
            Width: width,
            Height: height,
            DurationSeconds: Math.Round(actualDur, 2),
            SizeBytes: mp4Bytes.Length,
            ProviderUsed: providerUsed,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    public async Task<SocialVideoAssetResponse> ComposePostVideoAsync(
        byte[]? canvasPngBytes,
        byte[]? videoBytes,
        string? videoFileName,
        SocialVideoTrackSpec? videoSpec,
        IReadOnlyList<(byte[] Bytes, string FileName, SocialAudioTrackSpec Spec)> audioTracks,
        int width,
        int height,
        double totalDurationSeconds,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var outW = EnsureEven(Math.Clamp(width, 360, 1920));
        var outH = EnsureEven(Math.Clamp(height, 360, 1920));
        var totalDur = Math.Clamp(totalDurationSeconds, 2.0, 60.0);
        var durStr = totalDur.ToString("0.###", CultureInfo.InvariantCulture);

        var workDir = CreateTempWorkDir();
        try
        {
            var inputs = new StringBuilder();
            var filterParts = new List<string>();
            int nextInputIdx = 0;

            int? videoIdx = null;
            int? overlayIdx = null;

            if (videoBytes is { Length: > 0 })
            {
                var vExt = Path.GetExtension(videoFileName ?? ".mp4");
                if (string.IsNullOrWhiteSpace(vExt)) vExt = ".mp4";
                var vPath = Path.Combine(workDir, $"video{vExt}");
                await File.WriteAllBytesAsync(vPath, videoBytes, ct);
                videoIdx = nextInputIdx++;
                var loopFlag = (videoSpec?.Loop ?? true) ? "-stream_loop -1 " : string.Empty;
                inputs.Append($"{loopFlag}-i \"{vPath}\" ");
            }

            if (canvasPngBytes is { Length: > 0 })
            {
                var cPath = Path.Combine(workDir, "canvas.png");
                await File.WriteAllBytesAsync(cPath, canvasPngBytes, ct);
                overlayIdx = nextInputIdx++;
                inputs.Append($"-loop 1 -i \"{cPath}\" ");
            }

            if (videoIdx is null && overlayIdx is null)
                throw new ArgumentException("Nenhuma imagem ou vídeo fornecido para composição.");

            // Monta trilha visual [vout]
            if (videoIdx is not null && overlayIdx is not null)
            {
                var vTrimStart = Math.Max(0, videoSpec?.TrimStartSec ?? 0);
                var vTrimEnd = (videoSpec?.TrimEndSec ?? 0) > vTrimStart ? videoSpec!.TrimEndSec : 0;
                var vSpeed = Math.Clamp(videoSpec?.Speed ?? 1.0, 0.5, 2.0);
                var ptsFactor = (1.0 / vSpeed).ToString("0.###", CultureInfo.InvariantCulture);
                var trimPart = vTrimEnd > 0
                    ? $"trim=start={vTrimStart.ToString("0.###", CultureInfo.InvariantCulture)}:end={vTrimEnd.ToString("0.###", CultureInfo.InvariantCulture)},setpts=PTS-STARTPTS,"
                    : vTrimStart > 0
                        ? $"trim=start={vTrimStart.ToString("0.###", CultureInfo.InvariantCulture)},setpts=PTS-STARTPTS,"
                        : string.Empty;

                filterParts.Add($"[{videoIdx}:v]{trimPart}setpts={ptsFactor}*PTS,scale={outW}:{outH}:force_original_aspect_ratio=increase,crop={outW}:{outH},fps=30,format=rgba[vbase]");
                filterParts.Add($"[{overlayIdx}:v]scale={outW}:{outH},format=rgba[vov]");
                filterParts.Add($"[vbase][vov]overlay=0:0:shortest=0,trim=duration={durStr},setpts=PTS-STARTPTS,format=yuv420p[vout]");
            }
            else if (videoIdx is not null)
            {
                var vSpeed = Math.Clamp(videoSpec?.Speed ?? 1.0, 0.5, 2.0);
                var ptsFactor = (1.0 / vSpeed).ToString("0.###", CultureInfo.InvariantCulture);
                filterParts.Add($"[{videoIdx}:v]setpts={ptsFactor}*PTS,scale={outW}:{outH}:force_original_aspect_ratio=increase,crop={outW}:{outH},fps=30,trim=duration={durStr},setpts=PTS-STARTPTS,format=yuv420p[vout]");
            }
            else
            {
                filterParts.Add($"[{overlayIdx}:v]scale={outW}:{outH},fps=30,trim=duration={durStr},setpts=PTS-STARTPTS,format=yuv420p[vout]");
            }

            // Monta múltiplas trilhas de áudio com tempo inicial, corte, volume, velocidade e fade
            var mixLabels = new List<string>();

            // Se o vídeo enviado ou gravado pela câmera possuir áudio próprio e não estiver mudo, preserva no mix final
            if (videoIdx is not null && !(videoSpec?.Muted ?? false) && videoBytes is { Length: > 0 })
            {
                var vExtCheck = Path.GetExtension(videoFileName ?? ".mp4");
                if (string.IsNullOrWhiteSpace(vExtCheck)) vExtCheck = ".mp4";
                var vPathCheck = Path.Combine(workDir, $"video{vExtCheck}");
                if (File.Exists(vPathCheck) && await HasAudioStreamAsync(vPathCheck, ct))
                {
                    var vChain = new List<string>();
                    var vTrimStart = Math.Max(0, videoSpec?.TrimStartSec ?? 0);
                    var vTrimEnd = (videoSpec?.TrimEndSec ?? 0) > vTrimStart ? videoSpec!.TrimEndSec : 0;
                    if (vTrimStart > 0 || vTrimEnd > 0)
                    {
                        var st = vTrimStart.ToString("0.###", CultureInfo.InvariantCulture);
                        vChain.Add(vTrimEnd > 0
                            ? $"atrim=start={st}:end={vTrimEnd.ToString("0.###", CultureInfo.InvariantCulture)}"
                            : $"atrim=start={st}");
                        vChain.Add("asetpts=PTS-STARTPTS");
                    }
                    var vSpd = Math.Clamp(videoSpec?.Speed ?? 1.0, 0.5, 2.0);
                    if (Math.Abs(vSpd - 1.0) > 0.02)
                        vChain.Add($"atempo={vSpd.ToString("0.##", CultureInfo.InvariantCulture)}");
                    var vVol = Math.Clamp(videoSpec?.Volume ?? 1.0, 0.0, 2.0);
                    vChain.Add($"volume={vVol.ToString("0.##", CultureInfo.InvariantCulture)}");
                    vChain.Add("aformat=sample_rates=44100:channel_layouts=stereo");
                    filterParts.Add($"[{videoIdx}:a]{string.Join(",", vChain)}[vaud]");
                    mixLabels.Add("[vaud]");
                }
            }

            for (var i = 0; i < audioTracks.Count; i++)
            {
                var (bytes, fName, spec) = audioTracks[i];
                if (spec.Muted || bytes is not { Length: > 0 }) continue;
                var aExt = Path.GetExtension(fName);
                if (string.IsNullOrWhiteSpace(aExt)) aExt = ".mp3";
                var aPath = Path.Combine(workDir, $"audio_{i}{aExt}");
                await File.WriteAllBytesAsync(aPath, bytes, ct);
                var aIdx = nextInputIdx++;
                inputs.Append($"-i \"{aPath}\" ");

                var chain = new List<string>();
                if (spec.TrimStartSec > 0 || spec.TrimEndSec > spec.TrimStartSec)
                {
                    var st = Math.Max(0, spec.TrimStartSec).ToString("0.###", CultureInfo.InvariantCulture);
                    if (spec.TrimEndSec > spec.TrimStartSec)
                        chain.Add($"atrim=start={st}:end={spec.TrimEndSec.ToString("0.###", CultureInfo.InvariantCulture)}");
                    else
                        chain.Add($"atrim=start={st}");
                    chain.Add("asetpts=PTS-STARTPTS");
                }

                var spd = Math.Clamp(spec.Speed, 0.5, 2.0);
                if (Math.Abs(spd - 1.0) > 0.02)
                    chain.Add($"atempo={spd.ToString("0.##", CultureInfo.InvariantCulture)}");

                var vol = Math.Clamp(spec.Volume, 0.0, 2.0);
                chain.Add($"volume={vol.ToString("0.##", CultureInfo.InvariantCulture)}");

                if (spec.FadeInSec > 0.05)
                    chain.Add($"afade=t=in:st=0:d={Math.Min(spec.FadeInSec, 5.0).ToString("0.##", CultureInfo.InvariantCulture)}");

                if (spec.FadeOutSec > 0.05 && spec.TrimEndSec > spec.TrimStartSec)
                {
                    var clipDur = (spec.TrimEndSec - spec.TrimStartSec) / spd;
                    var foutSt = Math.Max(0, clipDur - spec.FadeOutSec);
                    chain.Add($"afade=t=out:st={foutSt.ToString("0.##", CultureInfo.InvariantCulture)}:d={Math.Min(spec.FadeOutSec, clipDur).ToString("0.##", CultureInfo.InvariantCulture)}");
                }

                var delayMs = Math.Max(0, (int)Math.Round(spec.StartSec * 1000));
                if (delayMs > 0)
                    chain.Add($"adelay={delayMs}|{delayMs}");

                chain.Add("aformat=sample_rates=44100:channel_layouts=stereo");
                var lbl = $"a{i}";
                filterParts.Add($"[{aIdx}:a]{string.Join(",", chain)}[{lbl}]");
                mixLabels.Add($"[{lbl}]");
            }

            // Se não houver áudio ativo, inclui trilha silenciosa para compatibilidade universal (Instagram/TikTok/WhatsApp)
            var silentIdx = nextInputIdx++;
            inputs.Append($"-f lavfi -t {durStr} -i anullsrc=channel_layout=stereo:sample_rate=44100 ");
            mixLabels.Add($"[{silentIdx}:a]");

            filterParts.Add($"{string.Join("", mixLabels)}amix=inputs={mixLabels.Count}:duration=longest:normalize=0,atrim=duration={durStr},asetpts=PTS-STARTPTS[aout]");

            var outPath = Path.Combine(workDir, "final_social.mp4");
            var filterComplex = string.Join(";", filterParts);
            var args = $"-y {inputs}-filter_complex \"{filterComplex}\" -map \"[vout]\" -map \"[aout]\" -c:v libx264 -preset veryfast -crf 22 -pix_fmt yuv420p -c:a aac -b:a 192k -t {durStr} -movflags +faststart \"{outPath}\"";

            var ok = await RunFfmpegAsync(args, ct);
            if (!ok || !File.Exists(outPath))
                throw new InvalidOperationException("Não foi possível finalizar o vídeo do post.");

            var finalBytes = await File.ReadAllBytesAsync(outPath, ct);
            var outName = $"social_post_{outW}x{outH}_{DateTime.UtcNow:HHmmss}.mp4";
            var stored = await _storage.SaveAsync("ai/social-exports", outName, finalBytes, "video/mp4", ct);

            sw.Stop();
            return new SocialVideoAssetResponse(
                StorageKey: stored.StorageKey,
                DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
                FileName: outName,
                ContentType: "video/mp4",
                Width: outW,
                Height: outH,
                DurationSeconds: Math.Round(totalDur, 2),
                SizeBytes: finalBytes.Length,
                ProviderUsed: "Social Studio Composer",
                ElapsedMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private async Task<IReadOnlyList<SocialNarratorVoiceInfo>> FetchOfficialElevenLabsVoicesAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            HttpResponseMessage? res = null;
            if (_config.ElevenLabsConfigured)
            {
                using var authReq = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
                authReq.Headers.TryAddWithoutValidation("xi-api-key", _config.ElevenLabsApiKey);
                res = await _http.SendAsync(authReq, cts.Token);
                if (!res.IsSuccessStatusCode)
                {
                    // Chaves restritas apenas a Text-to-Speech retornam 401 em /v1/voices; consulta o catálogo público oficial
                    res.Dispose();
                    res = null;
                }
            }

            if (res is null)
            {
                using var pubReq = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
                res = await _http.SendAsync(pubReq, cts.Token);
            }

            using (res)
            {
                if (!res.IsSuccessStatusCode) return Array.Empty<SocialNarratorVoiceInfo>();

                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
                if (!doc.RootElement.TryGetProperty("voices", out var voicesEl) || voicesEl.ValueKind != JsonValueKind.Array)
                    return Array.Empty<SocialNarratorVoiceInfo>();

                var result = new List<SocialNarratorVoiceInfo>();
                foreach (var v in voicesEl.EnumerateArray())
                {
                    var voiceId = v.TryGetProperty("voice_id", out var idEl) ? idEl.GetString() : null;
                    var name = v.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(voiceId) || string.IsNullOrWhiteSpace(name)) continue;

                    var previewUrl = v.TryGetProperty("preview_url", out var prevEl) ? prevEl.GetString() ?? string.Empty : string.Empty;
                    var description = v.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? string.Empty : string.Empty;
                    var gender = string.Empty;
                    var useCase = string.Empty;
                    var accent = string.Empty;

                    if (v.TryGetProperty("labels", out var labelsEl) && labelsEl.ValueKind == JsonValueKind.Object)
                    {
                        if (labelsEl.TryGetProperty("gender", out var gEl)) gender = gEl.GetString() ?? string.Empty;
                        if (labelsEl.TryGetProperty("use_case", out var uEl)) useCase = uEl.GetString() ?? string.Empty;
                        if (labelsEl.TryGetProperty("accent", out var aEl)) accent = aEl.GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(description) && labelsEl.TryGetProperty("description", out var ldEl))
                            description = ldEl.GetString() ?? string.Empty;
                    }

                    result.Add(new SocialNarratorVoiceInfo(
                        VoiceId: voiceId.Trim(),
                        Name: name.Trim(),
                        Gender: gender.Trim().ToLowerInvariant(),
                        UseCase: useCase.Trim(),
                        Accent: accent.Trim(),
                        Description: description.Trim(),
                        PreviewUrl: previewUrl.Trim()));
                }
                return result;
            }
        }
        catch
        {
            return Array.Empty<SocialNarratorVoiceInfo>();
        }
    }

    private async Task<string> ResolveValidatedElevenLabsVoiceIdAsync(string? requestedVoiceId, CancellationToken ct)
    {
        var candidate = (requestedVoiceId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(candidate))
            return candidate;

        var catalog = await GetNarratorVoicesAsync(ct);
        if (catalog.Voices.Count > 0)
            return catalog.Voices[0].VoiceId;

        throw new ArgumentException("Selecione um narrador da lista oficial.");
    }

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateDirectElevenLabsTtsAsync(
        string text, string voiceId, double speed, CancellationToken ct)
    {
        try
        {
            var endpoint = $"https://api.elevenlabs.io/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}?output_format=mp3_44100_128";
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("xi-api-key", _config.ElevenLabsApiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/mpeg"));
            req.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    text,
                    model_id = _config.ElevenLabsModelId,
                    voice_settings = new
                    {
                        stability = 0.48,
                        similarity_boost = 0.78,
                        style = 0.35,
                        use_speaker_boost = true,
                        speed = Math.Clamp(speed, 0.7, 1.2)
                    }
                }),
                Encoding.UTF8,
                "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(50));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;

            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            return bytes.Length > 256 ? (bytes, "audio/mpeg") : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> TryTransformVoiceElevenLabsStsAsync(
        byte[] audioBytes, string fileName, string voiceId, CancellationToken ct)
    {
        try
        {
            var endpoint = $"https://api.elevenlabs.io/v1/speech-to-speech/{Uri.EscapeDataString(voiceId)}?output_format=mp3_44100_128";
            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(audioBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(audioContent, "audio", string.IsNullOrWhiteSpace(fileName) ? "input.mp3" : fileName);
            form.Add(new StringContent("eleven_multilingual_sts_v2"), "model_id");
            form.Add(new StringContent("{\"stability\":0.5,\"similarity_boost\":0.8,\"style\":0.25,\"use_speaker_boost\":true}"), "voice_settings");

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("xi-api-key", _config.ElevenLabsApiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("audio/mpeg"));
            req.Content = form;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;

            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            return bytes.Length > 256 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(byte[] Bytes, string Provider)?> TryGenerateFalPremiumVideoAsync(
        string prompt, int width, int height, int durationSec, CancellationToken ct)
    {
        var aspect = width > height ? "16:9" : width < height ? "9:16" : "1:1";
        var klingDur = durationSec >= 8 ? "10" : "5";

        // 1. Kling 1.6 Standard (qualidade cinematográfica realista)
        var kling = await TryCallFalVideoEndpointAsync(
            "https://fal.run/fal-ai/kling-video/v1.6/standard/text-to-video",
            new { prompt, duration = klingDur, aspect_ratio = aspect },
            ct);
        if (kling is not null) return (kling, "Kling 1.6 Cinema (Pro)");

        // 2. MiniMax Video-01 (Hailuo — excelente movimento natural)
        var minimax = await TryCallFalVideoEndpointAsync(
            "https://fal.run/fal-ai/minimax/video-01",
            new { prompt, prompt_optimizer = true },
            ct);
        if (minimax is not null) return (minimax, "MiniMax Video-01 (Pro)");

        // 3. LTX-Video (fallback generativo rápido)
        var ltx = await TryCallFalVideoEndpointAsync(
            "https://fal.run/fal-ai/ltx-video",
            new { prompt, aspect_ratio = aspect },
            ct);
        if (ltx is not null) return (ltx, "LTX-Video (Pro)");

        return null;
    }

    private async Task<byte[]?> TryCallFalVideoEndpointAsync(string endpoint, object payload, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(150));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            if (doc.RootElement.TryGetProperty("video", out var vidEl) && vidEl.TryGetProperty("url", out var urlEl))
            {
                var url = urlEl.GetString();
                if (!string.IsNullOrWhiteSpace(url))
                {
                    using var dl = await _http.GetAsync(url, cts.Token);
                    if (dl.IsSuccessStatusCode)
                        return await dl.Content.ReadAsByteArrayAsync(cts.Token);
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]> AnimateMultiSceneToMp4Async(IReadOnlyList<byte[]> sceneImages, int width, int height, int durationSec, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var outPath = Path.Combine(workDir, "animated_multi.mp4");
            var clipPaths = new List<string>();
            var count = Math.Max(1, sceneImages.Count);
            var xfadeDur = count > 1 ? 0.5 : 0.0;
            // Cada clipe precisa compensar a sobreposição do xfade para manter a duração total exata
            var clipDur = Math.Max(2.0, (durationSec + xfadeDur * (count - 1)) / count);
            var framesPerClip = Math.Max(30, (int)Math.Ceiling(clipDur * 30));

            for (var i = 0; i < count; i++)
            {
                var imgPath = Path.Combine(workDir, $"scene_{i}.jpg");
                var clipPath = Path.Combine(workDir, $"clip_{i}.mp4");
                await File.WriteAllBytesAsync(imgPath, sceneImages[i], ct);

                // Movimentos cinematográficos distintos por cena (Zoom In + Pan Dir, Pan Esq + Zoom Out, Hero Zoom)
                var zoomExpr = (i % 3) switch
                {
                    0 => $"zoompan=z='min(1.0+0.28*on/{framesPerClip},1.28)':x='(iw-iw/zoom)*on/{framesPerClip}':y='(ih-ih/zoom)/2':d={framesPerClip}:s={width}x{height}:fps=30",
                    1 => $"zoompan=z='max(1.26-0.24*on/{framesPerClip},1.02)':x='(iw-iw/zoom)*(1-on/{framesPerClip})':y='(ih-ih/zoom)/2':d={framesPerClip}:s={width}x{height}:fps=30",
                    _ => $"zoompan=z='min(1.02+0.30*on/{framesPerClip},1.32)':x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':d={framesPerClip}:s={width}x{height}:fps=30"
                };

                var clipDurStr = clipDur.ToString("0.###", CultureInfo.InvariantCulture);
                var filter = $"scale={width * 2}:{height * 2}:force_original_aspect_ratio=increase,crop={width * 2}:{height * 2},{zoomExpr},format=yuv420p";
                var ok = await RunFfmpegAsync($"-y -loop 1 -i \"{imgPath}\" -vf \"{filter}\" -t {clipDurStr} -c:v libx264 -preset veryfast -crf 22 -pix_fmt yuv420p \"{clipPath}\"", ct);
                if (ok && File.Exists(clipPath))
                    clipPaths.Add(clipPath);
            }

            if (clipPaths.Count == 0)
                throw new InvalidOperationException("Falha ao animar vídeo curto.");

            var totalDurStr = durationSec.ToString(CultureInfo.InvariantCulture);
            if (clipPaths.Count == 1)
            {
                var okSingle = await RunFfmpegAsync(
                    $"-y -i \"{clipPaths[0]}\" -f lavfi -t {totalDurStr} -i anullsrc=channel_layout=stereo:sample_rate=44100 -map 0:v -map 1:a -c:v copy -c:a aac -b:a 128k -t {totalDurStr} -movflags +faststart \"{outPath}\"",
                    ct);
                if (!okSingle || !File.Exists(outPath))
                    throw new InvalidOperationException("Falha ao finalizar vídeo curto.");
                return await File.ReadAllBytesAsync(outPath, ct);
            }

            // Junta as cenas com transições cinematográficas xfade (fade / smoothleft) + trilha AAC compatível
            var inputsSb = new StringBuilder();
            for (var i = 0; i < clipPaths.Count; i++)
                inputsSb.Append($"-i \"{clipPaths[i]}\" ");
            inputsSb.Append($"-f lavfi -t {totalDurStr} -i anullsrc=channel_layout=stereo:sample_rate=44100 ");
            var silentIdx = clipPaths.Count;

            var xfFilters = new List<string>();
            var prevLabel = "[0:v]";
            for (var i = 1; i < clipPaths.Count; i++)
            {
                var offset = Math.Max(0.5, i * (clipDur - xfadeDur));
                var trans = i % 2 == 1 ? "fade" : "smoothleft";
                var outLabel = i == clipPaths.Count - 1 ? "[vfinal]" : $"[vx{i}]";
                xfFilters.Add($"{prevLabel}[{i}:v]xfade=transition={trans}:duration={xfadeDur.ToString("0.##", CultureInfo.InvariantCulture)}:offset={offset.ToString("0.###", CultureInfo.InvariantCulture)}{outLabel}");
                prevLabel = outLabel;
            }

            var filterComplex = string.Join(";", xfFilters);
            var okMulti = await RunFfmpegAsync(
                $"-y {inputsSb}-filter_complex \"{filterComplex}\" -map \"[vfinal]\" -map {silentIdx}:a -c:v libx264 -preset veryfast -crf 22 -pix_fmt yuv420p -c:a aac -b:a 128k -t {totalDurStr} -movflags +faststart \"{outPath}\"",
                ct);
            if (!okMulti || !File.Exists(outPath))
                throw new InvalidOperationException("Falha ao combinar cenas do vídeo curto.");

            return await File.ReadAllBytesAsync(outPath, ct);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private static async Task<bool> HasAudioStreamAsync(string filePath, CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ffprobe",
                Arguments = $"-v error -select_streams a -show_entries stream=codec_type -of csv=p=0 \"{filePath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return false;
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return !string.IsNullOrWhiteSpace(output);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<double> ProbeMediaDurationAsync(byte[] bytes, string ext, double fallback, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var path = Path.Combine(workDir, $"probe{ext}");
            await File.WriteAllBytesAsync(path, bytes, ct);
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ffprobe",
                Arguments = $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{path}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return fallback;
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : fallback;
        }
        catch
        {
            return fallback;
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private static async Task<bool> RunFfmpegAsync(string arguments, CancellationToken ct)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (proc is null) return false;
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        _ = await errTask;
        return proc.ExitCode == 0;
    }

    private static int EnsureEven(int value) => value % 2 == 0 ? value : value - 1;

    private static string CreateTempWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "myimgtools_social_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
