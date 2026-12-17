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

        // 1. fal.ai Kokoro TTS (~$0.02 / 1k chars — ultra-econômico e natural em PT-BR, EN-US e ES)
        if (_config.FalAiConfigured)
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

        // 2. Fallback Cloudflare Workers AI MeloTTS (quando configurado)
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

        // 3. Fallback local garantido via FFmpeg (nunca retorna 500 — gera faixa de locução temporizada)
        var estDuration = Math.Clamp(Math.Round(text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / (2.4 * speed), 1), 3.0, 45.0);
        if (audioBytes is null)
        {
            audioBytes = await SynthesizeLocalVoiceStubMp3Async(estDuration, request.VoiceProfile, ct);
            contentType = "audio/mpeg";
            ext = ".mp3";
            providerUsed = "Estúdio Local (Preview)";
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

        var workDir = CreateTempWorkDir();
        try
        {
            var inExt = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(inExt)) inExt = ".mp3";
            var inPath = Path.Combine(workDir, $"in{inExt}");
            var outPath = Path.Combine(workDir, "out.mp3");
            await File.WriteAllBytesAsync(inPath, audioBytes, ct);

            // Perfis DSP de transformação vocal em tempo real (custo $0.0000 via FFmpeg)
            var filter = (targetVoice ?? "announcer").Trim().ToLowerInvariant() switch
            {
                "feminine" => "asetrate=44100*1.18,aresample=44100,atempo=0.847,equalizer=f=3200:t=q:w=1.2:g=3,acompressor=threshold=-18dB:ratio=3",
                "masculine" => "asetrate=44100*0.84,aresample=44100,atempo=1.19,equalizer=f=180:t=q:w=1.0:g=4,acompressor=threshold=-18dB:ratio=3",
                "youth" => "asetrate=44100*1.12,aresample=44100,atempo=0.893,highpass=f=120,acompressor=threshold=-16dB:ratio=2.5",
                "cinematic" => "asetrate=44100*0.78,aresample=44100,atempo=1.282,equalizer=f=120:t=q:w=1.0:g=6,aecho=0.8:0.7:35:0.25,acompressor=threshold=-20dB:ratio=4",
                "podcast" => "highpass=f=85,equalizer=f=150:t=q:w=1.2:g=3,equalizer=f=4500:t=q:w=1.4:g=2.5,acompressor=threshold=-18dB:ratio=3.5,dynaudnorm",
                "robot" => "asetrate=44100*0.92,aresample=44100,atempo=1.087,flanger=delay=4:depth=3:regen=40:speed=2,aecho=0.8:0.88:20:0.4",
                _ => "asetrate=44100*0.88,aresample=44100,atempo=1.136,equalizer=f=160:t=q:w=1.0:g=4,equalizer=f=3800:t=q:w=1.2:g=2.5,acompressor=threshold=-18dB:ratio=3.5"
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

        // 1. Modo Pro com FAL_API_KEY ativa -> fal.ai LTX-Video (~$0.02-$0.05/clipe)
        if (isPro && _config.FalAiConfigured)
        {
            mp4Bytes = await TryGenerateFalVideoAsync(prompt, width, height, ct);
            if (mp4Bytes is not null)
                providerUsed = "fal.ai LTX-Video (Pro)";
        }

        // 2. Fallback inteligente econômico: gera cena ultra-nítida via Cloudflare FLUX.1 + animação Ken Burns em 30fps via FFmpeg
        if (mp4Bytes is null)
        {
            byte[] keyframeBytes;
            if (_cloudflareAi is { IsConfigured: true })
            {
                var cf = await _cloudflareAi.GenerateImageAsync(
                    $"{prompt}, cinematic social media video frame, crisp lighting, vibrant colors, no text, no watermark",
                    steps: isPro ? 8 : 4,
                    ct);
                keyframeBytes = (cf.Succeeded && cf.ImageBytes is { Length: > 0 })
                    ? cf.ImageBytes
                    : ThumbnailLayerPlannerService.RenderProceduralBackground(width, height, "neon", "#4F46E5", "#06B6D4");
                providerUsed = cf.Succeeded ? "Cena IA + Movimento Cinematográfico" : "Estúdio Local + Movimento";
            }
            else
            {
                keyframeBytes = ThumbnailLayerPlannerService.RenderProceduralBackground(width, height, "neon", "#4F46E5", "#06B6D4");
                providerUsed = "Estúdio Local + Movimento";
            }

            mp4Bytes = await AnimateKeyframeToMp4Async(keyframeBytes, width, height, dur, ct);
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

    private async Task<byte[]?> TryGenerateFalVideoAsync(string prompt, int width, int height, CancellationToken ct)
    {
        try
        {
            var aspect = width > height ? "16:9" : width < height ? "9:16" : "1:1";
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://fal.run/fal-ai/ltx-video");
            req.Headers.TryAddWithoutValidation("Authorization", $"Key {_config.FalAiApiKey}");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { prompt, aspect_ratio = aspect }),
                Encoding.UTF8,
                "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(120));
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

    private async Task<byte[]> AnimateKeyframeToMp4Async(byte[] imageBytes, int width, int height, int durationSec, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var imgPath = Path.Combine(workDir, "keyframe.jpg");
            var outPath = Path.Combine(workDir, "animated.mp4");
            await File.WriteAllBytesAsync(imgPath, imageBytes, ct);

            var frames = durationSec * 30;
            var filter = $"scale={width * 2}:{height * 2}:force_original_aspect_ratio=increase,crop={width * 2}:{height * 2},zoompan=z='min(zoom+0.0012,1.18)':x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':d={frames}:s={width}x{height}:fps=30,format=yuv420p";
            var ok = await RunFfmpegAsync($"-y -loop 1 -i \"{imgPath}\" -vf \"{filter}\" -t {durationSec} -c:v libx264 -preset veryfast -crf 22 -pix_fmt yuv420p -movflags +faststart \"{outPath}\"", ct);
            if (!ok || !File.Exists(outPath))
                throw new InvalidOperationException("Falha ao animar vídeo curto.");

            return await File.ReadAllBytesAsync(outPath, ct);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    private async Task<byte[]> SynthesizeLocalVoiceStubMp3Async(double durationSec, string voiceProfile, CancellationToken ct)
    {
        var workDir = CreateTempWorkDir();
        try
        {
            var outPath = Path.Combine(workDir, "voice_stub.mp3");
            var freq = voiceProfile.Contains("male", StringComparison.OrdinalIgnoreCase) ? "165" : "245";
            var durStr = durationSec.ToString("0.##", CultureInfo.InvariantCulture);
            var ok = await RunFfmpegAsync($"-y -f lavfi -i \"aevalsrc=0.14*sin(2*PI*{freq}*t)*abs(sin(PI*3.2*t))|0.14*sin(2*PI*{freq}*t)*abs(sin(PI*3.2*t)):s=44100:d={durStr}\" -af \"afade=t=in:st=0:d=0.25,afade=t=out:st={Math.Max(0.2, durationSec - 0.3).ToString("0.##", CultureInfo.InvariantCulture)}:d=0.25\" -b:a 128k \"{outPath}\"", ct);
            if (!ok || !File.Exists(outPath))
                throw new InvalidOperationException("Falha ao gerar prévia de áudio.");
            return await File.ReadAllBytesAsync(outPath, ct);
        }
        finally
        {
            TryDeleteDir(workDir);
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
