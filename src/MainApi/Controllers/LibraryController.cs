using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Aplication.Storage;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/library")]
[Authorize]
[Produces("application/json")]
public sealed class LibraryController : ControllerBase
{
    public const int FreeMaxItems = 4;
    public const int FreeRetentionDays = 30;
    public const int PaidMaxItems = 250;

    private readonly IUserLibraryItemRepository _libraryRepository;
    private readonly IUserAccountRepository _userRepository;
    private readonly IObjectStorageService? _objectStorage;
    private readonly string _hashSecret;

    public LibraryController(
        IUserLibraryItemRepository libraryRepository,
        IUserAccountRepository userRepository,
        IObjectStorageService? objectStorage = null,
        IConfiguration? configuration = null)
    {
        _libraryRepository = libraryRepository;
        _userRepository = userRepository;
        _objectStorage = objectStorage;
        _hashSecret = configuration?["OAuth2:SecretKey"] ?? "MyImgTools.Library.Integrity.Key";
    }

    public sealed record CreateLibraryItemRequest(
        string Category,
        string FolderName,
        string SubFolder,
        string Title,
        string OperationType,
        string ChangeDetails,
        string SourceService,
        string ThumbnailStorageKey,
        string AssetStorageKey,
        string AssetFileName,
        string AssetContentType,
        bool IsEcommerceKit = false,
        int? Width = null,
        int? Height = null);

    public sealed record LibraryItemDto(
        Guid Id,
        string Category,
        string FolderName,
        string SubFolder,
        string Title,
        string OperationType,
        string ChangeDetails,
        string SourceService,
        string ThumbnailStorageKey,
        string AssetStorageKey,
        string AssetFileName,
        string AssetContentType,
        bool IsEcommerceKit,
        int? Width,
        int? Height,
        DateTime CreatedAtUtc,
        DateTime? ExpiresAtUtc,
        int? DaysRemaining,
        bool WillBeEvictedNext,
        string OwnerHashShort);

    public sealed record LibraryOverviewResponse(
        string PlanTier,
        bool IsPersistent,
        int? RetentionDays,
        int MaxItems,
        int CurrentCount,
        IReadOnlyList<LibraryItemDto> Items);

    [HttpGet]
    [ProducesResponseType(typeof(LibraryOverviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<LibraryOverviewResponse>> ListMyLibrary(
        [FromQuery] string? category = null,
        CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { message = "Usuário autenticado não encontrado." });

        var now = DateTime.UtcNow;
        await _libraryRepository.PurgeExpiredForUserAsync(user.Id, now, cancellationToken);

        var (maxItems, isPersistent, retentionDays) = ResolvePlanPolicy(user.PlanTier);
        var items = await _libraryRepository.ListByUserAsync(user.Id, category, cancellationToken);

        // Proteção por hash de propriedade: garante que apenas itens íntegros pertencentes a este usuário sejam exibidos
        var verifiedItems = items
            .Where(i => VerifyOwnershipIntegrity(i, user.Id))
            .ToList();

        // Identifica o último (mais antigo) elemento quando o usuário está no limite do plano
        Guid? nextEvictionId = verifiedItems.Count >= maxItems
            ? verifiedItems[^1].Id
            : null;

        var dtoList = verifiedItems
            .Select(i => ToDto(i, now, nextEvictionId.HasValue && i.Id == nextEvictionId.Value))
            .ToList();

        return Ok(new LibraryOverviewResponse(
            PlanTier: user.PlanTier.ToString(),
            IsPersistent: isPersistent,
            RetentionDays: retentionDays,
            MaxItems: maxItems,
            CurrentCount: dtoList.Count,
            Items: dtoList));
    }

    [HttpPost]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(LibraryItemDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<LibraryItemDto>> SaveItem(
        [FromBody] CreateLibraryItemRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { message = "Usuário autenticado não encontrado." });

        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.AssetStorageKey))
            return BadRequest(new { message = "Title e AssetStorageKey são obrigatórios." });

        var now = DateTime.UtcNow;
        await _libraryRepository.PurgeExpiredForUserAsync(user.Id, now, cancellationToken);

        var thumbKey = string.IsNullOrWhiteSpace(request.ThumbnailStorageKey)
            ? request.AssetStorageKey.Trim()
            : request.ThumbnailStorageKey.Trim();
        var contentHash = ComputeContentHash(user.Id, request.AssetStorageKey.Trim());
        var ownerHash = ComputeOwnerHash(user.Id, request.AssetStorageKey.Trim(), thumbKey);

        // Proteção contra cópias acidentais/duplicadas pelo sistema para o mesmo usuário
        var existing = await _libraryRepository.GetByContentHashForUserAsync(user.Id, contentHash, cancellationToken);
        if (existing is not null && VerifyOwnershipIntegrity(existing, user.Id))
        {
            return Ok(ToDto(existing, now, false));
        }

        var (maxItems, isPersistent, retentionDays) = ResolvePlanPolicy(user.PlanTier);
        DateTime? expiresAtUtc = isPersistent ? null : now.AddDays(retentionDays ?? FreeRetentionDays);

        var entity = new UserLibraryItem(
            userAccountId: user.Id,
            category: request.Category,
            folderName: request.FolderName,
            subFolder: request.SubFolder,
            title: request.Title,
            operationType: request.OperationType,
            changeDetails: request.ChangeDetails,
            sourceService: request.SourceService,
            thumbnailStorageKey: thumbKey,
            assetStorageKey: request.AssetStorageKey,
            assetFileName: request.AssetFileName,
            assetContentType: request.AssetContentType,
            isEcommerceKit: request.IsEcommerceKit,
            width: request.Width,
            height: request.Height,
            expiresAtUtc: expiresAtUtc,
            ownerHash: ownerHash,
            contentHash: contentHash);

        await _libraryRepository.AddAsync(entity, cancellationToken);

        // Garante o limite de quantidade do plano (remove automaticamente o último/mais antigo elemento excedente)
        await _libraryRepository.TrimExcessForUserAsync(user.Id, maxItems, cancellationToken);

        return CreatedAtAction(nameof(ListMyLibrary), new { id = entity.Id }, ToDto(entity, now, false));
    }

    // Permite ao usuário salvar uma imagem própria (ou miniatura enviada para E-commerce) direto na Biblioteca
    [HttpPost("upload")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(LibraryItemDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<LibraryItemDto>> UploadReusableImage(
        IFormFile file,
        [FromForm] string? title = null,
        [FromForm] string? subFolder = null,
        [FromForm] string? changeDetails = null,
        [FromForm] int? width = null,
        [FromForm] int? height = null,
        [FromForm] bool skipLibraryRecord = false,
        CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized(new { message = "Usuário autenticado não encontrado." });

        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Arquivo de imagem obrigatório." });

        if (_objectStorage is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de armazenamento indisponível." });

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, cancellationToken);
        var bytes = ms.ToArray();

        var safeExt = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(safeExt) || safeExt.Length > 8)
            safeExt = ".webp";

        var folderPrefix = $"library/{user.Id:N}";
        var storedFileName = $"{Guid.NewGuid():N}{safeExt.ToLowerInvariant()}";
        var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? "image/webp" : file.ContentType;

        var saved = await _objectStorage.SaveAsync(folderPrefix, storedFileName, bytes, contentType, cancellationToken);
        var storageKey = saved.StorageKey;

        if (skipLibraryRecord)
        {
            return Ok(new
            {
                storageKey,
                fileName = file.FileName,
                contentType
            });
        }

        var now = DateTime.UtcNow;
        await _libraryRepository.PurgeExpiredForUserAsync(user.Id, now, cancellationToken);
        var (maxItems, isPersistent, retentionDays) = ResolvePlanPolicy(user.PlanTier);
        DateTime? expiresAtUtc = isPersistent ? null : now.AddDays(retentionDays ?? FreeRetentionDays);
        var contentHash = ComputeContentHash(user.Id, storageKey);
        var ownerHash = ComputeOwnerHash(user.Id, storageKey, storageKey);

        var entity = new UserLibraryItem(
            userAccountId: user.Id,
            category: "uploads",
            folderName: "Uploads",
            subFolder: string.IsNullOrWhiteSpace(subFolder) ? "Projetos" : subFolder.Trim(),
            title: string.IsNullOrWhiteSpace(title) ? file.FileName : title.Trim(),
            operationType: "upload",
            changeDetails: string.IsNullOrWhiteSpace(changeDetails) ? "Imagem enviada para uso em projetos" : changeDetails.Trim(),
            sourceService: "library",
            thumbnailStorageKey: storageKey,
            assetStorageKey: storageKey,
            assetFileName: file.FileName,
            assetContentType: contentType,
            isEcommerceKit: false,
            width: width,
            height: height,
            expiresAtUtc: expiresAtUtc,
            ownerHash: ownerHash,
            contentHash: contentHash);

        await _libraryRepository.AddAsync(entity, cancellationToken);
        await _libraryRepository.TrimExcessForUserAsync(user.Id, maxItems, cancellationToken);

        return CreatedAtAction(nameof(ListMyLibrary), new { id = entity.Id }, ToDto(entity, now, false));
    }

    [HttpGet("files/{*storageKey}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReadLibraryFile(string storageKey, CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized();

        if (_objectStorage is null || string.IsNullOrWhiteSpace(storageKey))
            return NotFound();

        // Garante isolamento: usuário só lê arquivos dentro do seu próprio prefixo library/{userId}/
        var expectedPrefix = $"library/{user.Id:N}/";
        if (!storageKey.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            return Forbid();

        var file = await _objectStorage.ReadAsync(storageKey, cancellationToken);
        if (file is null)
            return NotFound();

        return File(file.Value.Bytes, file.Value.ContentType, enableRangeProcessing: true);
    }

    // Gera URL assinada (SigV4) para download direto do Cloudflare R2 sem trafegar bytes pelo backend
    [HttpGet("{id:guid}/download-url")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDirectDownloadUrl(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized();

        var item = await _libraryRepository.GetByIdForUserAsync(id, user.Id, cancellationToken);
        if (item is null || !VerifyOwnershipIntegrity(item, user.Id))
            return NotFound(new { message = "Item não encontrado na sua biblioteca." });

        var fileName = string.IsNullOrWhiteSpace(item.AssetFileName)
            ? Path.GetFileName(item.AssetStorageKey)
            : item.AssetFileName;

        var presignedUrl = _objectStorage?.GetPresignedDownloadUrl(
            item.AssetStorageKey,
            fileName,
            TimeSpan.FromMinutes(10));

        if (!string.IsNullOrWhiteSpace(presignedUrl))
        {
            return Ok(new
            {
                downloadUrl = presignedUrl,
                isDirectCloudflare = true,
                fileName
            });
        }

        return Ok(new
        {
            downloadUrl = (string?)null,
            isDirectCloudflare = false,
            fileName
        });
    }

    // Gera um ticket assinado (HMAC-SHA256, 10 min) para streaming eficiente de prévia em baixa qualidade
    [HttpGet("{id:guid}/stream-ticket")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPreviewStreamTicket(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized();

        var item = await _libraryRepository.GetByIdForUserAsync(id, user.Id, cancellationToken);
        if (item is null || !VerifyOwnershipIntegrity(item, user.Id))
            return NotFound(new { message = "Item não encontrado na sua biblioteca." });

        var kind = DetectMediaKind(item.AssetContentType, item.AssetFileName);
        if (kind is not ("audio" or "video"))
            return BadRequest(new { message = "Este item não é um áudio ou vídeo para streaming." });

        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        var uid = user.Id.ToString("N");
        var sig = ComputeStreamSignature(id, uid, exp);
        var streamUrl = $"/api/v1/library/{id:D}/preview-stream?uid={uid}&exp={exp}&sig={sig}";

        return Ok(new
        {
            streamUrl,
            mediaKind = kind,
            quality = "low-preview",
            expiresAtUnix = exp
        });
    }

    // Streaming progressivo (HTTP 206 Range Requests) em baixa qualidade (32kbps áudio / 480p CRF 32 +faststart vídeo)
    [HttpGet("{id:guid}/preview-stream")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamLowQualityPreview(
        Guid id,
        [FromQuery] string uid,
        [FromQuery] long exp,
        [FromQuery] string sig,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(sig) || !Guid.TryParseExact(uid, "N", out var userId))
            return Unauthorized();

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp)
            return Unauthorized(new { message = "Ticket de streaming expirado." });

        var expectedSig = ComputeStreamSignature(id, uid, exp);
        if (sig.Length != expectedSig.Length || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(sig),
            Encoding.UTF8.GetBytes(expectedSig)))
            return Unauthorized();

        var item = await _libraryRepository.GetByIdForUserAsync(id, userId, cancellationToken);
        if (item is null || !VerifyOwnershipIntegrity(item, userId))
            return NotFound();

        if (_objectStorage is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var kind = DetectMediaKind(item.AssetContentType, item.AssetFileName);
        if (kind is not ("audio" or "video"))
            return BadRequest();

        var cacheDir = Path.Combine(Path.GetTempPath(), "myimgtools_stream_cache");
        Directory.CreateDirectory(cacheDir);
        var outExt = kind == "audio" ? ".mp3" : ".mp4";
        var outMime = kind == "audio" ? "audio/mpeg" : "video/mp4";
        var cachedPath = Path.Combine(cacheDir, $"{item.Id:N}_low{outExt}");

        if (!System.IO.File.Exists(cachedPath) || new FileInfo(cachedPath).Length == 0)
        {
            var original = await _objectStorage.ReadAsync(item.AssetStorageKey, cancellationToken);
            if (original is null)
                return NotFound();

            var srcExt = Path.GetExtension(item.AssetFileName);
            if (string.IsNullOrWhiteSpace(srcExt) || srcExt.Length > 8)
                srcExt = outExt;

            var tmpIn = Path.Combine(cacheDir, $"{item.Id:N}_{Guid.NewGuid():N}_src{srcExt}");
            var tmpOut = Path.Combine(cacheDir, $"{item.Id:N}_{Guid.NewGuid():N}_low{outExt}");
            try
            {
                await System.IO.File.WriteAllBytesAsync(tmpIn, original.Value.Bytes, cancellationToken);

                // Baixa qualidade otimizada para prévia rápida e economia de banda (Range + faststart)
                var ffmpegArgs = kind == "audio"
                    ? $"-y -i \"{tmpIn}\" -vn -ac 1 -ar 22050 -b:a 32k -f mp3 \"{tmpOut}\""
                    : $"-y -i \"{tmpIn}\" -vf \"scale='min(480,iw)':-2\" -c:v libx264 -preset ultrafast -crf 32 -r 24 -c:a aac -ac 1 -b:a 48k -movflags +faststart \"{tmpOut}\"";

                var transcoded = await RunFfmpegPreviewAsync(ffmpegArgs, cancellationToken);
                if (transcoded && System.IO.File.Exists(tmpOut) && new FileInfo(tmpOut).Length > 0)
                {
                    System.IO.File.Move(tmpOut, cachedPath, overwrite: true);
                }
                else
                {
                    // Fallback seguro: entrega com Range Processing caso ffmpeg não esteja disponível
                    return File(original.Value.Bytes, original.Value.ContentType, enableRangeProcessing: true);
                }
            }
            finally
            {
                try { if (System.IO.File.Exists(tmpIn)) System.IO.File.Delete(tmpIn); } catch { }
                try { if (System.IO.File.Exists(tmpOut)) System.IO.File.Delete(tmpOut); } catch { }
            }
        }

        Response.Headers["Cache-Control"] = "private, max-age=300";
        Response.Headers["Content-Disposition"] = "inline";
        return PhysicalFile(cachedPath, outMime, enableRangeProcessing: true);
    }

    private string ComputeStreamSignature(Guid itemId, string uid, long exp)
    {
        var keyBytes = Encoding.UTF8.GetBytes(_hashSecret);
        var payload = Encoding.UTF8.GetBytes($"stream|{itemId:N}|{uid}|{exp}");
        using var hmac = new HMACSHA256(keyBytes);
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static string DetectMediaKind(string? contentType, string? fileName)
    {
        var ct = (contentType ?? string.Empty).ToLowerInvariant();
        var fn = (fileName ?? string.Empty).ToLowerInvariant();
        if (ct.StartsWith("audio/") || fn.EndsWith(".mp3") || fn.EndsWith(".wav") || fn.EndsWith(".m4a") || fn.EndsWith(".ogg") || fn.EndsWith(".webm"))
            return ct.StartsWith("video/") ? "video" : "audio";
        if (ct.StartsWith("video/") || fn.EndsWith(".mp4") || fn.EndsWith(".mov") || fn.EndsWith(".mkv"))
            return "video";
        return "other";
    }

    private static async Task<bool> RunFfmpegPreviewAsync(string arguments, CancellationToken ct)
    {
        try
        {
            using var proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start()) return false;
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stderrTask, stdoutTask);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteItem(Guid id, CancellationToken cancellationToken = default)
    {
        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return Unauthorized();

        var item = await _libraryRepository.GetByIdForUserAsync(id, user.Id, cancellationToken);
        if (item is null)
            return NotFound(new { message = "Item não encontrado na sua biblioteca." });

        await _libraryRepository.DeleteAsync(item, cancellationToken);
        return NoContent();
    }

    private async Task<UserAccount?> ResolveAuthenticatedUserAsync(CancellationToken cancellationToken)
    {
        var sub = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (Guid.TryParse(sub, out var userId))
        {
            var byId = await _userRepository.GetByIdAsync(userId, cancellationToken);
            if (byId is not null) return byId;
        }

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (!string.IsNullOrWhiteSpace(username))
            return await _userRepository.GetByUsernameAsync(username, cancellationToken);

        return null;
    }

    public static (int MaxItems, bool IsPersistent, int? RetentionDays) ResolvePlanPolicy(UserPlanTier planTier)
        => planTier == UserPlanTier.Paid
            ? (PaidMaxItems, true, null)
            : (FreeMaxItems, false, FreeRetentionDays);

    private string ComputeOwnerHash(Guid userId, string assetKey, string thumbKey)
    {
        var keyBytes = Encoding.UTF8.GetBytes(_hashSecret);
        var payload = Encoding.UTF8.GetBytes($"{userId:N}|{assetKey.Trim()}|{thumbKey.Trim()}");
        using var hmac = new HMACSHA256(keyBytes);
        return Convert.ToHexString(hmac.ComputeHash(payload)).ToLowerInvariant();
    }

    private static string ComputeContentHash(Guid userId, string assetKey)
    {
        var payload = Encoding.UTF8.GetBytes($"{userId:N}:{assetKey.Trim().ToLowerInvariant()}");
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    private bool VerifyOwnershipIntegrity(UserLibraryItem item, Guid authenticatedUserId)
    {
        if (item.UserAccountId != authenticatedUserId)
            return false;

        if (string.IsNullOrWhiteSpace(item.OwnerHash))
            return true;

        var expected = ComputeOwnerHash(authenticatedUserId, item.AssetStorageKey, item.ThumbnailStorageKey);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(item.OwnerHash),
            Encoding.UTF8.GetBytes(expected));
    }

    private static LibraryItemDto ToDto(UserLibraryItem item, DateTime utcNow, bool willBeEvictedNext)
    {
        int? daysRemaining = item.ExpiresAtUtc.HasValue
            ? Math.Max(0, (int)Math.Ceiling((item.ExpiresAtUtc.Value - utcNow).TotalDays))
            : null;

        var hashShort = !string.IsNullOrWhiteSpace(item.OwnerHash) && item.OwnerHash.Length >= 12
            ? item.OwnerHash[..12]
            : item.Id.ToString("N")[..12];

        return new LibraryItemDto(
            Id: item.Id,
            Category: item.Category,
            FolderName: NormalizeUtf8Display(item.FolderName),
            SubFolder: NormalizeUtf8Display(item.SubFolder),
            Title: NormalizeUtf8Display(item.Title),
            OperationType: item.OperationType,
            ChangeDetails: NormalizeUtf8Display(item.ChangeDetails),
            SourceService: item.SourceService,
            ThumbnailStorageKey: item.ThumbnailStorageKey,
            AssetStorageKey: item.AssetStorageKey,
            AssetFileName: NormalizeUtf8Display(item.AssetFileName),
            AssetContentType: item.AssetContentType,
            IsEcommerceKit: item.IsEcommerceKit,
            Width: item.Width,
            Height: item.Height,
            CreatedAtUtc: item.CreatedAtUtc,
            ExpiresAtUtc: item.ExpiresAtUtc,
            DaysRemaining: daysRemaining,
            WillBeEvictedNext: willBeEvictedNext,
            OwnerHashShort: hashShort);
    }

    private static string NormalizeUtf8Display(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (!value.Contains('Ã') && !value.Contains('Â') && !value.Contains('â'))
            return value;

        try
        {
            var latin1Bytes = Encoding.Latin1.GetBytes(value);
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(latin1Bytes);
        }
        catch
        {
            return value;
        }
    }
}
