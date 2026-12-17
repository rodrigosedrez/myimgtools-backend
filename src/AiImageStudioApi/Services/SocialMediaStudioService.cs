using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aplication.Storage;

namespace AiImageStudioApi.Services;

public sealed record SocialTtsRequest(
    string Text,
    string VoiceProfile = "pt_female",
    string Locale = "pt-BR",
    double Speed = 1.0);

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

public interface ISocialMediaStudioService
{
    IReadOnlyList<FreeMusicTrackInfo> GetFreeMusicCatalog();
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

    public IReadOnlyList<FreeMusicTrackInfo> GetFreeMusicCatalog() => FreeCatalog;

    public async Task<SocialAudioAssetResponse> GenerateTtsAsync(SocialTtsRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var text = (request.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Informe o texto para gerar o áudio.");
        if (text.Length > 1500)
            text = text[..1500];

        var speed = Math.Clamp(request.Speed, 0.7, 1.5);
        byte[]? audioBytes = null;
        string contentType = "audio/mpeg";
        string ext = ".mp3";
        string providerUsed = "Motor de Voz Local";

        // 0. ElevenLabs API Oficial (Padrão Ouro — 10 narradores humanos HD em PT-BR, EN-US e ES-419)
        if (_config.ElevenLabsConfigured)
        {
            var directEl = await TryGenerateDirectElevenLabsTtsAsync(text, request.VoiceProfile, speed, ct);
            if (directEl is not null)
            {
                audioBytes = directEl.Value.Bytes;
                contentType = directEl.Value.ContentType;
                ext = ".mp3";
                providerUsed = "ElevenLabs Official (Multilingual v2)";
            }
        }

        // 1. fal.ai ElevenLabs Multilingual v2 (Qualidade Estúdio Pro via fal.ai)
        if (audioBytes is null && _config.FalAiConfigured)
        {
            var elResult = await TryGenerateFalElevenLabsTtsAsync(text, request.VoiceProfile, speed, ct);
            if (elResult is not null)
            {
                audioBytes = elResult.Value.Bytes;
                contentType = elResult.Value.ContentType;
                ext = contentType.Contains("wav", StringComparison.OrdinalIgnoreCase) ? ".wav" : ".mp3";
                providerUsed = "ElevenLabs Multilingual v2 (Pro)";
            }
        }

        // 2. fal.ai Kokoro TTS (fallback econômico neural)
        if (audioBytes is null && _config.FalAiConfigured)
        {
            var falResult = await TryGenerateFalKokoroTtsAsync(text, request.VoiceProfile, request.Locale, speed, ct);
            if (falResult is not null)
            {
                audioBytes = falResult.Value.Bytes;
                contentType = falResult.Value.ContentType;
                ext = contentType.Contains("wav", StringComparison.OrdinalIgnoreCase) ? ".wav" : ".mp3";
                providerUsed = "Kokoro Neural TTS";
            }
        }

        // 2. OpenAI Neural TTS (tts-1) quando configurado
        if (audioBytes is null && _config.OpenAiConfigured)
        {
            var oaResult = await TryGenerateOpenAiTtsAsync(text, request.VoiceProfile, speed, ct);
            if (oaResult is not null)
            {
                audioBytes = oaResult.Value.Bytes;
                contentType = oaResult.Value.ContentType;
                ext = ".mp3";
                providerUsed = "OpenAI Neural TTS";
            }
        }

        // 3. Microsoft Edge Neural TTS (vozes neurais humanas reais em PT-BR, EN-US e ES-419 — gratuito e cristalino)
        if (audioBytes is null)
        {
            var edgeBytes = await TryGenerateEdgeNeuralTtsAsync(text, request.VoiceProfile, request.Locale, speed, ct);
            if (edgeBytes is { Length: > 256 })
            {
                audioBytes = edgeBytes;
                contentType = "audio/mpeg";
                ext = ".mp3";
                providerUsed = "Neural Voice HD";
            }
        }

        // 4. Fallback Cloudflare Workers AI MeloTTS (EN/ES)
        if (audioBytes is null && !string.IsNullOrWhiteSpace(_config.CloudflareAiAccountId) && !string.IsNullOrWhiteSpace(_config.CloudflareAiApiToken))
        {
            var cfResult = await TryGenerateCloudflareTtsAsync(text, request.Locale, ct);
            if (cfResult is not null)
            {
                audioBytes = cfResult.Value.Bytes;
                contentType = cfResult.Value.ContentType;
                ext = ".mp3";
                providerUsed = "Cloudflare Neural TTS";
            }
        }

        // 5. Fallback offline com fala real via espeak-ng (nunca gera bipe inaudível)
        var estDuration = Math.Clamp(Math.Round(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / (2.4 * speed), 1), 2.0, 45.0);
        if (audioBytes is null)
        {
            audioBytes = await SynthesizeOfflineEspeakMp3Async(text, request.VoiceProfile, request.Locale, speed, ct);
            contentType = "audio/mpeg";
            ext = ".mp3";
            providerUsed = "Voz Local Offline";
        }

        var actualDuration = await ProbeMediaDurationAsync(audioBytes, ext, estDuration, ct);
        var fileName = $"social_tts_{DateTime.UtcNow:HHmmss}{ext}";
        var stored = await _storage.SaveAsync("ai/social-audio", fileName, audioBytes, contentType, ct);

        sw.Stop();
        return new SocialAudioAssetResponse(
            StorageKey: stored.StorageKey,
            DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
            FileName: fileName,
            ContentType: contentType,
            DurationSeconds: Math.Round(actualDuration, 2),
            SizeBytes: audioBytes.Length,
            ProviderUsed: providerUsed,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    public async Task<SocialAudioAssetResponse> TransformVoiceAsync(byte[] audioBytes, string fileName, string targetVoice, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (audioBytes is null || audioBytes.Length == 0)
            throw new ArgumentException("Envie um arquivo de áudio válido.");

        var normalizedTarget = (targetVoice ?? "announcer").Trim().ToLowerInvariant();

        // 1. ElevenLabs Speech-to-Speech Oficial (troca de voz 100% humana preservando ritmo e emoção!)
        if (_config.ElevenLabsConfigured && normalizedTarget != "robot")
        {
            var stsBytes = await TryTransformVoiceElevenLabsStsAsync(audioBytes, fileName, normalizedTarget, ct);
            if (stsBytes is { Length: > 256 })
            {
                var stsDur = await ProbeMediaDurationAsync(stsBytes, ".mp3", 5.0, ct);
                var stsName = $"voice_el_{normalizedTarget}_{DateTime.UtcNow:HHmmss}.mp3";
                var stsStored = await _storage.SaveAsync("ai/social-audio", stsName, stsBytes, "audio/mpeg", ct);
                sw.Stop();
                return new SocialAudioAssetResponse(
                    StorageKey: stsStored.StorageKey,
                    DownloadUrl: $"/api/v1/files/{stsStored.StorageKey}",
                    FileName: stsName,
                    ContentType: "audio/mpeg",
                    DurationSeconds: Math.Round(stsDur, 2),
                    SizeBytes: stsBytes.Length,
                    ProviderUsed: $"ElevenLabs Speech-to-Speech ({normalizedTarget})",
                    ElapsedMs: sw.ElapsedMilliseconds);
            }
        }

        var workDir = CreateTempWorkDir();
        try
        {
            var inExt = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(inExt)) inExt = ".mp3";
            var inPath = Path.Combine(workDir, $"in{inExt}");
            var outPath = Path.Combine(workDir, "out.mp3");
            await File.WriteAllBytesAsync(inPath, audioBytes, ct);

            // Perfis DSP de fallback (alinhados aos 10 perfis unificados de voz quando ElevenLabs STS não estiver ativo)
            var filter = normalizedTarget switch
            {
                "female_natural" or "feminine" => "asetrate=44100*1.16,aresample=44100,atempo=0.862,equalizer=f=3200:t=q:w=1.2:g=3,acompressor=threshold=-18dB:ratio=3",
                "female_warm" => "asetrate=44100*1.12,aresample=44100,atempo=0.893,equalizer=f=2400:t=q:w=1.2:g=2,lowpass=f=8500,acompressor=threshold=-18dB:ratio=2.5",
                "female_energetic" => "asetrate=44100*1.20,aresample=44100,atempo=0.833,equalizer=f=4000:t=q:w=1.2:g=3.5,acompressor=threshold=-16dB:ratio=3",
                "female_executive" => "asetrate=44100*1.10,aresample=44100,atempo=0.909,highpass=f=90,equalizer=f=3000:t=q:w=1.1:g=2.5,dynaudnorm",
                "female_young" or "youth" => "asetrate=44100*1.22,aresample=44100,atempo=0.820,highpass=f=120,acompressor=threshold=-16dB:ratio=2.5",
                "male_cinematic" or "cinematic" => "asetrate=44100*0.78,aresample=44100,atempo=1.282,equalizer=f=120:t=q:w=1.0:g=6,aecho=0.8:0.7:35:0.25,acompressor=threshold=-20dB:ratio=4",
                "male_conversational" or "podcast" => "asetrate=44100*0.92,aresample=44100,atempo=1.087,highpass=f=85,equalizer=f=150:t=q:w=1.2:g=3,equalizer=f=4500:t=q:w=1.4:g=2.5,acompressor=threshold=-18dB:ratio=3.5,dynaudnorm",
                "male_energetic" => "asetrate=44100*0.95,aresample=44100,atempo=1.053,equalizer=f=3600:t=q:w=1.2:g=3,acompressor=threshold=-16dB:ratio=3",
                "male_storyteller" => "asetrate=44100*0.86,aresample=44100,atempo=1.163,equalizer=f=140:t=q:w=1.0:g=4,lowpass=f=9000,acompressor=threshold=-18dB:ratio=3",
                "robot" => "asetrate=44100*0.92,aresample=44100,atempo=1.087,flanger=delay=4:depth=3:regen=40:speed=2,aecho=0.8:0.88:20:0.4",
                _ => "asetrate=44100*0.84,aresample=44100,atempo=1.19,equalizer=f=160:t=q:w=1.0:g=4,equalizer=f=3800:t=q:w=1.2:g=2.5,acompressor=threshold=-18dB:ratio=3.5"
            };

            var ok = await RunFfmpegAsync($"-y -i \"{inPath}\" -af \"{filter}\" -ar 44100 -ac 2 -b:a 160k \"{outPath}\"", ct);
            if (!ok || !File.Exists(outPath))
                throw new InvalidOperationException("Não foi possível transformar o áudio.");

            var outBytes = await File.ReadAllBytesAsync(outPath, ct);
            var duration = await ProbeMediaDurationAsync(outBytes, ".mp3", 5.0, ct);
            var outName = $"voice_{targetVoice}_{DateTime.UtcNow:HHmmss}.mp3";
            var stored = await _storage.SaveAsync("ai/social-audio", outName, outBytes, "audio/mpeg", ct);

            sw.Stop();
            return new SocialAudioAssetResponse(
                StorageKey: stored.StorageKey,
                DownloadUrl: $"/api/v1/files/{stored.StorageKey}",
                FileName: outName,
                ContentType: "audio/mpeg",
                DurationSeconds: Math.Round(duration, 2),
                SizeBytes: outBytes.Length,
                ProviderUsed: $"Transformador Vocal ({targetVoice})",
                ElapsedMs: sw.ElapsedMilliseconds);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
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
                "tech-electro" => "0.18*sin(2*PI*146.83*t)*exp(-6*mod(t,0.48))+0.14*sin(2*PI*293.66*t)*(mod(t,0.24)<0.12)+0.10*sin(2*PI*587.33*t)*abs(sin(PI*2.06*t))",
                _ => "0.17*sin(2*PI*196*t)*(0.7+0.3*sin(2*PI*0.35*t))+0.13*sin(2*PI*246.94*t)+0.11*sin(2*PI*293.66*t)+0.09*sin(2*PI*98*t)*exp(-3*mod(t,0.73))"
            };

            var fadeOutStart = Math.Max(0.5, dur - 1.5).ToString("0.##", CultureInfo.InvariantCulture);
            var durStr = dur.ToString(CultureInfo.InvariantCulture);
            var args = $"-y -f lavfi -i \"aevalsrc={expr}|{expr}:s=44100:d={durStr}\" -af \"lowpass=f=3600,aecho=0.8:0.75:40:0.25,afade=t=in:st=0:d=0.8,afade=t=out:st={fadeOutStart}:d=1.4\" -b:a 160k \"{outPath}\"";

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

    public static string ResolveOfficialElevenLabsVoiceId(string voiceProfile) =>
        (voiceProfile ?? "female_natural").Trim().ToLowerInvariant() switch
        {
            // 10 vozes oficiais ElevenLabs (disponíveis em todas as contas)
            "female_warm" => "EXAVITQu4vr4xnSDxMaL",          // Sarah (Warm & Soft)
            "female_energetic" => "cgSgspJ2msm6clMCkdW9",     // Jessica (Energetic Reels)
            "female_executive" => "XB0fDUnXU5powFXDhCwa",     // Charlotte (Commercial)
            "female_young" or "youth" => "pFZP5JQG7iQjIQuC4Bku", // Lily (Young Creator)
            "feminine" => "21m00Tcm4TlvDq8ikWAM",             // Rachel (Natural Female)
            "male_announcer" or "pt_male" or "announcer" or "masculine" => "nPczCjzI2devNBz1zQrb", // Brian (Pro Announcer)
            "male_cinematic" or "cinematic" => "pNInz6obpgDQGcFmaJgB", // Adam (Cinematic Trailer)
            "male_conversational" or "podcast" => "iP95p4xoKVk53GoZ742B", // Chris (Podcast)
            "male_energetic" => "TX3LPaxmHKxFdv7VOQHJ",       // Liam (Dynamic Youth)
            "male_storyteller" => "JBFqnCBsd6RMkjVDRZzb",     // George (Documentary)
            _ => "21m00Tcm4TlvDq8ikWAM"                       // Rachel (Default Natural)
        };

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateDirectElevenLabsTtsAsync(
        string text, string voiceProfile, double speed, CancellationToken ct)
    {
        try
        {
            var voiceId = ResolveOfficialElevenLabsVoiceId(voiceProfile);
            var endpoint = $"https://api.elevenlabs.io/v1/text-to-speech/{voiceId}?output_format=mp3_44100_128";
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
        byte[] audioBytes, string fileName, string targetVoice, CancellationToken ct)
    {
        try
        {
            var voiceId = ResolveOfficialElevenLabsVoiceId(targetVoice);
            var endpoint = $"https://api.elevenlabs.io/v1/speech-to-speech/{voiceId}?output_format=mp3_44100_128";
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

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateFalElevenLabsTtsAsync(
        string text, string voiceProfile, double speed, CancellationToken ct)
    {
        try
        {
            // ElevenLabs Multilingual v2 via fal.ai — 10 vozes de estúdio em PT-BR, EN-US e ES-419
            var voice = (voiceProfile ?? "female_natural").Trim().ToLowerInvariant() switch
            {
                "female_warm" => "Sarah",
                "female_energetic" => "Jessica",
                "female_executive" => "Charlotte",
                "female_young" => "Lily",
                "male_announcer" or "pt_male" => "Brian",
                "male_cinematic" => "Adam",
                "male_conversational" => "Chris",
                "male_energetic" => "Liam",
                "male_storyteller" => "George",
                _ => "Rachel"
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://fal.run/fal-ai/elevenlabs/tts/multilingual-v2");
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    text,
                    voice,
                    stability = 0.5,
                    similarity_boost = 0.78,
                    speed = Math.Clamp(speed, 0.7, 1.2)
                }),
                Encoding.UTF8,
                "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(50));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            string? audioUrl = null;
            if (doc.RootElement.TryGetProperty("audio", out var audioEl) && audioEl.TryGetProperty("url", out var urlEl))
                audioUrl = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(audioUrl)) return null;

            using var dl = await _http.GetAsync(audioUrl, cts.Token);
            if (!dl.IsSuccessStatusCode) return null;
            var bytes = await dl.Content.ReadAsByteArrayAsync(cts.Token);
            var ctHeader = dl.Content.Headers.ContentType?.MediaType ?? "audio/mpeg";
            return bytes.Length > 256 ? (bytes, ctHeader) : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateFalKokoroTtsAsync(
        string text, string voiceProfile, string locale, double speed, CancellationToken ct)
    {
        try
        {
            var loc = (locale ?? "pt-BR").ToLowerInvariant();
            var (endpoint, voice) = loc.StartsWith("en")
                ? ("https://fal.run/fal-ai/kokoro/american-english", voiceProfile.Contains("male") ? "am_michael" : "af_heart")
                : loc.StartsWith("es")
                    ? ("https://fal.run/fal-ai/kokoro/spanish", voiceProfile.Contains("male") ? "em_alex" : "ef_dora")
                    : ("https://fal.run/fal-ai/kokoro/brazilian-portuguese", voiceProfile.Contains("male") ? "pm_alex" : "pf_dora");

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { prompt = text, voice, speed }),
                Encoding.UTF8,
                "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
            using var res = await _http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            string? audioUrl = null;
            if (doc.RootElement.TryGetProperty("audio", out var audioEl) && audioEl.TryGetProperty("url", out var urlEl))
                audioUrl = urlEl.GetString();
            if (string.IsNullOrWhiteSpace(audioUrl)) return null;

            using var dl = await _http.GetAsync(audioUrl, cts.Token);
            if (!dl.IsSuccessStatusCode) return null;
            var bytes = await dl.Content.ReadAsByteArrayAsync(cts.Token);
            var ctHeader = dl.Content.Headers.ContentType?.MediaType ?? "audio/wav";
            return (bytes, ctHeader);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateCloudflareTtsAsync(string text, string locale, CancellationToken ct)
    {
        try
        {
            var lang = locale.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? "es" : "en";
            if (locale.StartsWith("pt", StringComparison.OrdinalIgnoreCase)) return null; // MeloTTS não cobre PT-BR nativamente
            var endpoint = $"https://api.cloudflare.com/client/v4/accounts/{_config.CloudflareAiAccountId}/ai/run/@cf/myshell-ai/melotts";
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.CloudflareAiApiToken);
            req.Content = new StringContent(JsonSerializer.Serialize(new { prompt = text, lang }), Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("result", out var resEl) && resEl.TryGetProperty("audio", out var b64El))
            {
                var b64 = b64El.GetString();
                if (!string.IsNullOrWhiteSpace(b64))
                    return (Convert.FromBase64String(b64), "audio/mpeg");
            }
            return null;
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

    private async Task<(byte[] Bytes, string ContentType)?> TryGenerateOpenAiTtsAsync(
        string text, string voiceProfile, double speed, CancellationToken ct)
    {
        try
        {
            var voice = (voiceProfile ?? "female_natural").Trim().ToLowerInvariant() switch
            {
                "female_warm" => "shimmer",
                "female_energetic" or "female_young" => "coral",
                "female_executive" => "alloy",
                "male_announcer" or "male_cinematic" or "pt_male" => "onyx",
                "male_conversational" or "male_energetic" => "echo",
                "male_storyteller" => "fable",
                _ => "nova"
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/speech");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { model = "tts-1", input = text, voice, speed = Math.Clamp(speed, 0.5, 2.0), response_format = "mp3" }),
                Encoding.UTF8,
                "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));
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

    private async Task<byte[]?> TryGenerateEdgeNeuralTtsAsync(
        string text, string voiceProfile, string locale, double speed, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var loc = (locale ?? "pt-BR").ToLowerInvariant();
            var profile = (voiceProfile ?? "female_natural").Trim().ToLowerInvariant();
            var voice = loc.StartsWith("en")
                ? profile switch
                {
                    "female_warm" => "en-US-AriaNeural",
                    "female_energetic" => "en-US-MichelleNeural",
                    "female_executive" => "en-US-EmmaMultilingualNeural",
                    "female_young" => "en-US-AnaNeural",
                    "male_announcer" or "pt_male" => "en-US-GuyNeural",
                    "male_cinematic" => "en-US-AndrewMultilingualNeural",
                    "male_conversational" => "en-US-ChristopherNeural",
                    "male_energetic" => "en-US-BrianMultilingualNeural",
                    "male_storyteller" => "en-US-SteffanNeural",
                    _ => "en-US-JennyNeural"
                }
                : loc.StartsWith("es")
                    ? profile switch
                    {
                        "female_warm" => "es-ES-ElviraNeural",
                        "female_energetic" => "es-CO-SalomeNeural",
                        "female_executive" => "es-AR-ElenaNeural",
                        "female_young" => "es-MX-LarissaNeural",
                        "male_announcer" or "pt_male" => "es-MX-JorgeNeural",
                        "male_cinematic" => "es-ES-AlvaroNeural",
                        "male_conversational" => "es-CO-GonzaloNeural",
                        "male_energetic" => "es-AR-TomasNeural",
                        "male_storyteller" => "es-MX-LibertoNeural",
                        _ => "es-MX-DaliaNeural"
                    }
                    : profile switch
                    {
                        "female_warm" => "pt-BR-ThalitaMultilingualNeural",
                        "female_energetic" => "pt-BR-ManuelaNeural",
                        "female_executive" => "pt-BR-GiovannaNeural",
                        "female_young" => "pt-BR-LeticiaNeural",
                        "male_announcer" or "pt_male" => "pt-BR-AntonioNeural",
                        "male_cinematic" => "pt-BR-FabioNeural",
                        "male_conversational" => "pt-BR-DonatoNeural",
                        "male_energetic" => "pt-BR-JulioNeural",
                        "male_storyteller" => "pt-BR-ValerioNeural",
                        _ => "pt-BR-FranciscaNeural"
                    };

            var ratePct = (int)Math.Round((Math.Clamp(speed, 0.7, 1.5) - 1.0) * 100);
            var rateArg = ratePct >= 0 ? $"+{ratePct}%" : $"{ratePct}%";

            var textPath = Path.Combine(workDir, "tts.txt");
            var rawMp3 = Path.Combine(workDir, "edge_raw.mp3");
            var normMp3 = Path.Combine(workDir, "edge_norm.mp3");
            await File.WriteAllTextAsync(textPath, text, Encoding.UTF8, ct);

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "edge-tts",
                ArgumentList = { "--voice", voice, $"--rate={rateArg}", "--file", textPath, "--write-media", rawMp3 },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(35));
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            _ = await errTask;

            if (proc.ExitCode != 0 || !File.Exists(rawMp3) || new FileInfo(rawMp3).Length < 256)
                return null;

            // Normaliza volume para ficar alto, limpo e nítido em celulares e redes sociais
            var normOk = await RunFfmpegAsync($"-y -i \"{rawMp3}\" -af \"loudnorm=I=-14:TP=-1.5:LRA=11\" -ar 44100 -ac 2 -b:a 160k \"{normMp3}\"", ct);
            return normOk && File.Exists(normMp3)
                ? await File.ReadAllBytesAsync(normMp3, ct)
                : await File.ReadAllBytesAsync(rawMp3, ct);
        }
        catch
        {
            return null;
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private async Task<byte[]> SynthesizeOfflineEspeakMp3Async(
        string text, string voiceProfile, string locale, double speed, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var loc = (locale ?? "pt-BR").ToLowerInvariant();
            var isMale = voiceProfile.Contains("male", StringComparison.OrdinalIgnoreCase);
            var lang = loc.StartsWith("en") ? "en-us" : loc.StartsWith("es") ? "es-419" : "pt-br";
            var voice = isMale ? $"{lang}+m3" : $"{lang}+f3";
            var wpm = (int)Math.Round(155 * Math.Clamp(speed, 0.7, 1.5));

            var textPath = Path.Combine(workDir, "espeak.txt");
            var wavPath = Path.Combine(workDir, "espeak.wav");
            var mp3Path = Path.Combine(workDir, "espeak.mp3");
            await File.WriteAllTextAsync(textPath, text, Encoding.UTF8, ct);

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "espeak-ng",
                ArgumentList = { "-v", voice, "-s", wpm.ToString(CultureInfo.InvariantCulture), "-a", "200", "-f", textPath, "-w", wavPath },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync(ct);
            }

            if (File.Exists(wavPath) && new FileInfo(wavPath).Length > 256)
            {
                var ok = await RunFfmpegAsync($"-y -i \"{wavPath}\" -af \"loudnorm=I=-14:TP=-1.5:LRA=11\" -ar 44100 -ac 2 -b:a 160k \"{mp3Path}\"", ct);
                if (ok && File.Exists(mp3Path))
                    return await File.ReadAllBytesAsync(mp3Path, ct);
            }

            throw new InvalidOperationException("Não foi possível sintetizar a narração neste momento.");
        }
        finally
        {
            TryDeleteDir(workDir);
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
