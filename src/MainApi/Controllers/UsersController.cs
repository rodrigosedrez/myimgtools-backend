using System.Security.Claims;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Infrastructure.Context;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/users")]
[Produces("application/json")]
public class UsersController : ControllerBase
{
    private readonly IUserAccountRepository _userRepository;
    private readonly ICreditTransactionRepository _creditTransactionRepository;
    private readonly IPortalEmailService? _emailService;
    private readonly IConfiguration? _configuration;
    private readonly AppDbContext? _db;
    private readonly IPromoCodeService? _promoService;
    private readonly IPortalAdminSettingsService? _adminSettings;

    public UsersController(
        IUserAccountRepository userRepository,
        ICreditTransactionRepository creditTransactionRepository,
        IPortalEmailService? emailService = null,
        IConfiguration? configuration = null,
        AppDbContext? db = null,
        IPromoCodeService? promoService = null,
        IPortalAdminSettingsService? adminSettings = null)
    {
        _userRepository = userRepository;
        _creditTransactionRepository = creditTransactionRepository;
        _emailService = emailService;
        _configuration = configuration;
        _db = db;
        _promoService = promoService;
        _adminSettings = adminSettings;
    }

    public sealed record RegisterUserRequest(string Username, string Email, string Password, string? PromoCode = null, string? LocalIp = null, string? PreferredLocale = null);
    public sealed record RedeemPromoCodeRequest(string Code, string? LocalIp = null);
    public sealed record AdminCreateUserRequest(string Username, string Email, string Password, bool IsAdmin = false, UserPlanTier PlanTier = UserPlanTier.Free, int? InitialCredits = null);
    public sealed record UpdateUserStatusRequest(bool IsActive);
    public sealed record UpdateUserPlanRequest(UserPlanTier PlanTier);
    public sealed record UpdateUserPreferencesRequest(string? PreferredTheme, string? PreferredLocale);
    public sealed record ChangeMyPasswordRequest(string NewPassword, string? CurrentPassword = null);
    public sealed record GrantCreditsRequest(int Amount, CreditTransactionType Type = CreditTransactionType.Purchase, string Reason = "Recarga de créditos", string? ExternalReference = null);
    public sealed record DeleteOwnAccountRequest(string ConfirmText, string? Password = null);
    public sealed record ConsumeCreditsRequest(int Amount, string Reason, string? ExternalReference = null);
    public sealed record CreditTransactionResponse(
        Guid Id,
        CreditTransactionType Type,
        int Amount,
        int BalanceAfter,
        string Reason,
        string? ExternalReference,
        DateTime CreatedAtUtc);
    public sealed record UserCreditsSummaryResponse(
        Guid UserId,
        string Username,
        UserPlanTier PlanTier,
        byte QueuePriority,
        int CreditBalance,
        IReadOnlyList<CreditTransactionResponse> RecentTransactions,
        int TotalCreditsSpent = 0,
        int TotalCreditsReceived = 0);
    public sealed record UserAccountResponse(
        Guid Id,
        string Username,
        string Email,
        string Role,
        UserPlanTier PlanTier,
        byte QueuePriority,
        int CreditBalance,
        string PreferredTheme,
        string PreferredLocale,
        bool IsAdmin,
        bool HasAdminKey,
        string[] AllowedScopes,
        bool IsActive,
        DateTime CreatedAtUtc,
        bool GoogleConnected = false,
        string? GoogleEmail = null,
        bool FacebookConnected = false,
        string? FacebookEmail = null,
        string? CreditRegionLocale = null);

    // Cadastro público de novos usuários comuns (nunca concede chave de Admin)
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserAccountResponse>> Register(
        [FromBody] RegisterUserRequest request,
        CancellationToken cancellationToken)
    {
        var locale = !string.IsNullOrWhiteSpace(request.PreferredLocale)
            ? request.PreferredLocale
            : Request.Headers.AcceptLanguage.FirstOrDefault();
        return await CreateUserInternalAsync(request.Username, request.Email, request.Password, isAdmin: false, UserPlanTier.Free, initialCredits: null, cancellationToken, locale);
    }

    // Criação de usuários pelo Administrador único (JWT Admin ou Header X-Admin-Key)
    [HttpPost]
    [AllowAnonymous]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserAccountResponse>> CreateByAdmin(
        [FromBody] AdminCreateUserRequest request,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador (JWT Admin ou X-Admin-Key)." });

        return await CreateUserInternalAsync(request.Username, request.Email, request.Password, request.IsAdmin, request.PlanTier, request.InitialCredits, cancellationToken);
    }

    // Listagem de usuários (somente Administrador único)
    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType(typeof(IReadOnlyList<UserAccountResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<UserAccountResponse>>> GetAll(CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador (JWT Admin ou X-Admin-Key)." });

        var users = await _userRepository.GetAllAsync(cancellationToken);
        return Ok(users.Select(ToResponse).ToList());
    }

    // Perfil do usuário autenticado
    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserAccountResponse>> Me(CancellationToken cancellationToken)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return NotFound(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        return Ok(ToResponse(user));
    }

    // Atualiza preferências visuais vinculadas ao usuário (tema dark/light e localidade en-US/pt-BR/es-419)
    [HttpPatch("me/preferences")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserAccountResponse>> UpdateMyPreferences(
        [FromBody] UpdateUserPreferencesRequest request,
        CancellationToken cancellationToken)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return NotFound(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        try
        {
            user.UpdatePreferences(request.PreferredTheme, request.PreferredLocale);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        await _userRepository.UpdateAsync(user, cancellationToken);
        return Ok(ToResponse(user));
    }

    // Alterar ou definir/gerar nova senha diretamente no perfil do usuário autenticado
    [HttpPost("me/password")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ChangeMyPassword(
        [FromBody] ChangeMyPasswordRequest request,
        CancellationToken cancellationToken)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return Unauthorized(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Trim().Length < 8)
            return BadRequest(new { message = "A nova senha deve ter pelo menos 8 caracteres." });

        if (!string.IsNullOrWhiteSpace(request.CurrentPassword) &&
            !PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash))
        {
            return BadRequest(new { message = "Senha atual incorreta." });
        }

        user.UpdatePasswordHash(PasswordHasher.Hash(request.NewPassword.Trim()));
        await _userRepository.UpdateAsync(user, cancellationToken);

        return Ok(new { message = "Senha atualizada com sucesso!" });
    }

    // Desvincular provedor social (google ou facebook) da conta autenticada
    [HttpDelete("me/social/{provider}")]
    [Authorize]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<UserAccountResponse>> UnlinkSocial(
        string provider,
        CancellationToken cancellationToken)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return Unauthorized();

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound();

        try
        {
            user.UnlinkSocialAccount(provider);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        await _userRepository.UpdateAsync(user, cancellationToken);
        return Ok(ToResponse(user));
    }

    // Valida a chave única de Admin (X-Admin-Key)
    [HttpGet("admin-key/verify")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> VerifyAdminKey(CancellationToken cancellationToken)
    {
        var suppliedKey = Request.Headers["X-Admin-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(suppliedKey))
            return Unauthorized(new { valid = false, message = "Informe o header 'X-Admin-Key'." });

        var admin = await _userRepository.GetSingleAdminAsync(cancellationToken);
        if (admin is null || !PasswordHasher.Verify(suppliedKey, admin.AdminKeyHash))
            return Unauthorized(new { valid = false, message = "Chave de administrador inválida." });

        return Ok(new
        {
            valid = true,
            adminUserId = admin.Id,
            adminUsername = admin.Username,
            singleAdminEnforced = true
        });
    }

    // Ativar / desativar usuário comum (somente Administrador único)
    [HttpPatch("{id:guid}/status")]
    [AllowAnonymous]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserAccountResponse>> UpdateStatus(
        Guid id,
        [FromBody] UpdateUserStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador." });

        var user = await _userRepository.GetByIdAsync(id, cancellationToken);
        if (user is null)
            return NotFound();

        if (user.IsAdmin && !request.IsActive)
            return Conflict(new { message = "Não é permitido desativar o único usuário Administrador." });

        user.SetActive(request.IsActive);
        await _userRepository.UpdateAsync(user, cancellationToken);
        return Ok(ToResponse(user));
    }

    // Alterar plano do usuário (Free / Standard / Pro) — controla prioridade na fila RabbitMQ
    [HttpPatch("{id:guid}/plan")]
    [AllowAnonymous]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(UserAccountResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserAccountResponse>> UpdatePlan(
        Guid id,
        [FromBody] UpdateUserPlanRequest request,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador." });

        var user = await _userRepository.GetByIdAsync(id, cancellationToken);
        if (user is null)
            return NotFound();

        var wasPaid = user.PlanTier == UserPlanTier.Paid;
        user.UpdatePlanTier(request.PlanTier);
        await _userRepository.UpdateAsync(user, cancellationToken);

        // Usuários pagantes que deixam de pagar mantêm arquivos existentes na biblioteca por até 1 ano (365 dias)
        if (wasPaid && request.PlanTier == UserPlanTier.Free && _db is not null)
        {
            var graceExpiry = DateTime.UtcNow.AddDays(BillingController.PaidPostCancelRetentionDays);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "UserLibraryItems" SET "ExpiresAtUtc" = {graceExpiry}, "UpdatedAtUtc" = {DateTime.UtcNow} WHERE "UserAccountId" = {user.Id} AND ("ExpiresAtUtc" IS NULL OR "ExpiresAtUtc" < {graceExpiry})""",
                cancellationToken);
        }

        return Ok(ToResponse(user));
    }

    // Saldo e extrato de créditos do usuário autenticado
    [HttpGet("me/credits")]
    [Authorize]
    [ProducesResponseType(typeof(UserCreditsSummaryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserCreditsSummaryResponse>> GetMyCredits(
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return NotFound(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        var allTransactions = await _creditTransactionRepository.GetByUserIdAsync(user.Id, 10000, cancellationToken);
        var totalSpent = allTransactions.Where(t => t.Amount < 0).Sum(t => Math.Abs(t.Amount));
        var totalReceived = allTransactions.Where(t => t.Amount > 0).Sum(t => t.Amount);
        var recent = allTransactions.Take(Math.Clamp(limit, 1, 200)).Select(ToCreditResponse).ToList();
        return Ok(new UserCreditsSummaryResponse(
            user.Id,
            user.Username,
            user.PlanTier,
            user.PlanTier.ToRabbitMqPriority(),
            user.CreditBalance,
            recent,
            totalSpent,
            totalReceived));
    }

    // Debita créditos do usuário autenticado (retorna 402 Payment Required se saldo insuficiente)
    [HttpPost("me/credits/consume")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(CreditTransactionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CreditTransactionResponse>> ConsumeMyCredits(
        [FromBody] ConsumeCreditsRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Amount <= 0)
            return BadRequest(new { message = "A quantidade de créditos a consumir deve ser maior que zero." });

        if (string.IsNullOrWhiteSpace(request.Reason))
            return BadRequest(new { message = "Informe o motivo do consumo de créditos." });

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return NotFound(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        // Bloqueia uso de créditos pagos fora do idioma em que o serviço foi contratado/pago
        if (!IsOfficialEnvAdmin(user) && !string.IsNullOrWhiteSpace(user.CreditRegionLocale))
        {
            var rawActiveLocale = Request.Headers["X-Active-Locale"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(rawActiveLocale))
            {
                var activeLocale = PortalEmailConfig.NormalizeLocale(rawActiveLocale);
                if (!string.Equals(activeLocale, user.CreditRegionLocale, StringComparison.OrdinalIgnoreCase))
                {
                    var lockedLabel = user.CreditRegionLocale switch
                    {
                        "pt-BR" => "Português (BR)",
                        "es-419" => "Español (LATAM)",
                        _ => "English (US)"
                    };
                    var errMsg = activeLocale switch
                    {
                        "pt-BR" => $"Seus créditos pagos só podem ser utilizados no idioma em que o serviço foi pago ({lockedLabel}). Volte para {lockedLabel} para utilizá-los.",
                        "es-419" => $"Tus créditos pagos solo pueden utilizarse en el idioma en que pagaste el servicio ({lockedLabel}). Vuelve a {lockedLabel} para usarlos.",
                        _ => $"Your paid credits can only be used in the language where you paid for the service ({lockedLabel}). Switch back to {lockedLabel} to use them."
                    };
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        error = "credit_locale_mismatch",
                        lockedLocale = user.CreditRegionLocale,
                        activeLocale,
                        message = errMsg
                    });
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ExternalReference) &&
            await _creditTransactionRepository.ExistsByExternalReferenceAsync(request.ExternalReference, cancellationToken))
            return Conflict(new { message = $"Transação com referência externa '{request.ExternalReference}' já foi processada." });

        if (!user.HasSufficientCredits(request.Amount))
            return StatusCode(StatusCodes.Status402PaymentRequired, new
            {
                error = "insufficient_credits",
                message = "Saldo de créditos insuficiente para realizar esta operação.",
                availableCredits = user.CreditBalance,
                requiredCredits = request.Amount
            });

        var tx = user.ConsumeCredits(request.Amount, request.Reason, request.ExternalReference);
        await _userRepository.UpdateAsync(user, cancellationToken);
        await _creditTransactionRepository.AddAsync(tx, cancellationToken);

        return Ok(ToCreditResponse(tx));
    }

    // Saldo e extrato de créditos de qualquer usuário (somente Administrador único)
    [HttpGet("{id:guid}/credits")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(UserCreditsSummaryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserCreditsSummaryResponse>> GetUserCreditsByAdmin(
        Guid id,
        [FromQuery] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador." });

        var user = await _userRepository.GetByIdAsync(id, cancellationToken);
        if (user is null)
            return NotFound();

        var allTransactions = await _creditTransactionRepository.GetByUserIdAsync(user.Id, 10000, cancellationToken);
        var totalSpent = allTransactions.Where(t => t.Amount < 0).Sum(t => Math.Abs(t.Amount));
        var totalReceived = allTransactions.Where(t => t.Amount > 0).Sum(t => t.Amount);
        var recent = allTransactions.Take(Math.Clamp(limit, 1, 200)).Select(ToCreditResponse).ToList();
        return Ok(new UserCreditsSummaryResponse(
            user.Id,
            user.Username,
            user.PlanTier,
            user.PlanTier.ToRabbitMqPriority(),
            user.CreditBalance,
            recent,
            totalSpent,
            totalReceived));
    }

    // Conceder/recarregar créditos para um usuário (somente Administrador único ou webhook autenticado via X-Admin-Key)
    [HttpPost("{id:guid}/credits/grant")]
    [AllowAnonymous]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(CreditTransactionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<CreditTransactionResponse>> GrantCreditsByAdmin(
        Guid id,
        [FromBody] GrantCreditsRequest request,
        CancellationToken cancellationToken)
    {
        if (!await IsAuthorizedSingleAdminAsync(cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao único usuário Administrador." });

        if (request.Amount <= 0)
            return BadRequest(new { message = "A quantidade de créditos deve ser maior que zero." });

        if (request.Type == CreditTransactionType.Consumption)
            return BadRequest(new { message = "Use o endpoint de consumo para debitar créditos." });

        var user = await _userRepository.GetByIdAsync(id, cancellationToken);
        if (user is null)
            return NotFound();

        if (!string.IsNullOrWhiteSpace(request.ExternalReference) &&
            await _creditTransactionRepository.ExistsByExternalReferenceAsync(request.ExternalReference, cancellationToken))
            return Conflict(new { message = $"Transação com referência externa '{request.ExternalReference}' já foi processada." });

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "Recarga de créditos" : request.Reason;
        var tx = user.AddCredits(request.Amount, request.Type, reason, request.ExternalReference);
        await _userRepository.UpdateAsync(user, cancellationToken);
        await _creditTransactionRepository.AddAsync(tx, cancellationToken);

        return Ok(ToCreditResponse(tx));
    }

    [HttpGet("me/promo-status")]
    [Authorize]
    public async Task<IActionResult> GetMyPromoStatus(CancellationToken cancellationToken)
    {
        if (_promoService is null)
            return Ok(new UserPromoStatusDto(false, null, 0, null, false, null));

        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        var status = await _promoService.GetUserStatusAsync(user.Id, cancellationToken);
        return Ok(status);
    }

    [HttpPost("me/promo-code")]
    [Authorize]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    public async Task<IActionResult> RedeemMyPromoCode(
        [FromBody] RedeemPromoCodeRequest request,
        CancellationToken cancellationToken)
    {
        if (_promoService is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Serviço de códigos promocionais indisponível." });

        var user = await ResolveAuthenticatedUserAsync(cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        var publicIp = ExtractPublicIp();
        var localIp = !string.IsNullOrWhiteSpace(request.LocalIp)
            ? request.LocalIp
            : Request.Headers["X-Client-Local-Ip"].FirstOrDefault();

        var result = await _promoService.RedeemAsync(user.Id, request.Code, publicIp, localIp, cancellationToken);
        if (!result.Succeeded)
            return StatusCode(result.StatusCode, new { message = result.Message });

        return Ok(new
        {
            redeemed = true,
            code = result.Code,
            promotionalCredits = result.CreditsGranted,
            creditBalance = result.NewBalance,
            message = result.Message
        });
    }

    private string ExtractPublicIp()
    {
        var cfIp = Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfIp)) return cfIp.Trim();
        var xff = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(xff)) return xff.Split(',')[0].Trim();
        var xReal = Request.Headers["X-Real-IP"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(xReal)) return xReal.Trim();
        return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private async Task<UserAccount?> ResolveAuthenticatedUserAsync(CancellationToken ct)
    {
        var claimId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var claimName = User.FindFirstValue(ClaimTypes.Name);
        var claimEmail = User.FindFirstValue(ClaimTypes.Email);

        UserAccount? user = null;
        if (Guid.TryParse(claimId, out var userId))
            user = await _userRepository.GetByIdAsync(userId, ct);
        if (user is null && !string.IsNullOrWhiteSpace(claimName))
            user = await _userRepository.GetByUsernameAsync(claimName, ct);
        if (user is null && !string.IsNullOrWhiteSpace(claimEmail))
            user = await _userRepository.GetByEmailAsync(claimEmail, ct);
        return user;
    }

    // Exclusão permanente da própria conta pelo usuário autenticado (LGPD / GDPR)
    [HttpDelete("me")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteMyAccount(
        [FromBody] DeleteOwnAccountRequest request,
        CancellationToken cancellationToken)
    {
        var confirm = (request?.ConfirmText ?? string.Empty).Trim().ToUpperInvariant();
        if (confirm is not ("EXCLUIR" or "DELETE" or "ELIMINAR"))
            return BadRequest(new { message = "Digite EXCLUIR (ou DELETE / ELIMINAR) para confirmar a exclusão definitiva da conta." });

        var claimId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var claimName = User.FindFirstValue(ClaimTypes.Name);
        var claimEmail = User.FindFirstValue(ClaimTypes.Email);

        UserAccount? user = null;
        if (Guid.TryParse(claimId, out var userId))
            user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null && !string.IsNullOrWhiteSpace(claimName))
            user = await _userRepository.GetByUsernameAsync(claimName, cancellationToken);
        if (user is null && !string.IsNullOrWhiteSpace(claimEmail))
            user = await _userRepository.GetByEmailAsync(claimEmail, cancellationToken);

        if (user is null)
            return NotFound(new { message = "Conta não encontrada." });

        if (IsOfficialEnvAdmin(user))
            return Conflict(new { message = "Contas de Administrador definidas no servidor não podem ser autoexcluídas pelo painel." });

        if (!string.IsNullOrWhiteSpace(request?.Password) &&
            !PasswordHasher.Verify(request.Password, user.PasswordHash))
        {
            return BadRequest(new { message = "Senha atual incorreta." });
        }

        if (_db is null)
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "Banco de dados indisponível para exclusão." });

        await using var dbTx = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var uid = user.Id;

            await _db.UserLibraryItems.Where(x => x.UserAccountId == uid).ExecuteDeleteAsync(cancellationToken);
            await _db.CreditTransactions.Where(x => x.UserAccountId == uid).ExecuteDeleteAsync(cancellationToken);
            await _db.PlatformPresets.Where(x => x.OwnerId == uid && !x.IsSystemDefault).ExecuteDeleteAsync(cancellationToken);

            var jobIds = await _db.ImageProcessingJobs
                .Where(x => x.OwnerId == uid)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);
            if (jobIds.Count > 0)
            {
                await _db.ProcessedImages.Where(x => jobIds.Contains(x.ProcessingJobId)).ExecuteDeleteAsync(cancellationToken);
                await _db.ImageProcessingJobs.Where(x => x.OwnerId == uid).ExecuteDeleteAsync(cancellationToken);
            }

            await _db.MediaAssets.Where(x => x.OwnerId == uid).ExecuteDeleteAsync(cancellationToken);
            await _db.UserAccounts.Where(x => x.Id == uid).ExecuteDeleteAsync(cancellationToken);

            await dbTx.CommitAsync(cancellationToken);
        }
        catch
        {
            await dbTx.RollbackAsync(cancellationToken);
            throw;
        }

        return Ok(new
        {
            deleted = true,
            message = "Sua conta e todos os dados associados foram excluídos permanentemente."
        });
    }

    private async Task<ActionResult<UserAccountResponse>> CreateUserInternalAsync(
        string username,
        string email,
        string password,
        bool isAdmin,
        UserPlanTier planTier,
        int? initialCredits,
        CancellationToken cancellationToken,
        string? preferredLocale = null)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Trim().Length < 3)
            return BadRequest(new { message = "Username deve ter pelo menos 3 caracteres." });

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return BadRequest(new { message = "Informe um e-mail válido." });

        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
            return BadRequest(new { message = "A senha deve ter pelo menos 6 caracteres." });

        if (isAdmin && await _userRepository.AnyAdminExistsAsync(cancellationToken))
            return Conflict(new { message = "Somente um único usuário pode possuir privilégios e chave de Administrador." });

        if (await _userRepository.GetByUsernameAsync(username, cancellationToken) is not null)
            return Conflict(new { message = $"O usuário '{username}' já existe." });

        if (await _userRepository.GetByEmailAsync(email, cancellationToken) is not null)
            return Conflict(new { message = $"O e-mail '{email}' já está cadastrado." });

        var resolvedInitialCredits = initialCredits ?? (planTier == UserPlanTier.Free
            ? (_adminSettings?.GetCurrent().FreePlanInitialCredits ?? UserPlanTier.Free.DefaultInitialCredits())
            : planTier.DefaultInitialCredits());

        var scopes = string.Join(' ', OAuth2Scopes.StandardUserScopes);
        var entity = new UserAccount(
            username: username,
            email: email,
            passwordHash: PasswordHasher.Hash(password),
            isAdmin: false,
            allowedScopes: scopes,
            adminKeyHash: null,
            planTier: planTier,
            initialCredits: resolvedInitialCredits);

        var normLocale = PortalEmailConfig.NormalizeLocale(preferredLocale);
        entity.UpdatePreferences(entity.PreferredTheme, normLocale);

        await _userRepository.AddAsync(entity, cancellationToken);

        if (entity.CreditBalance > 0)
        {
            var initialTx = new CreditTransaction(
                entity.Id,
                CreditTransactionType.InitialGrant,
                entity.CreditBalance,
                entity.CreditBalance,
                $"Créditos iniciais do plano {entity.PlanTier}");
            await _creditTransactionRepository.AddAsync(initialTx, cancellationToken);
        }

        if (_emailService is not null && !string.IsNullOrWhiteSpace(entity.Email))
        {
            var targetEmail = entity.Email;
            var targetUser = entity.Username;
            var targetLocale = entity.PreferredLocale;
            _ = Task.Run(() => _emailService.SendWelcomeEmailAsync(targetEmail, targetUser, targetLocale));
        }

        return CreatedAtAction(nameof(Me), new { id = entity.Id }, ToResponse(entity));
    }

    private async Task<bool> IsAuthorizedSingleAdminAsync(CancellationToken cancellationToken)
    {
        // 1. Verifica header X-Admin-Key contra o hash da chave única do Admin no banco
        var suppliedKey = Request.Headers["X-Admin-Key"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(suppliedKey))
        {
            var admin = await _userRepository.GetSingleAdminAsync(cancellationToken);
            if (admin is not null && PasswordHasher.Verify(suppliedKey, admin.AdminKeyHash))
                return true;
        }

        // 2. Verifica JWT autenticado com role Admin e escopo users.manage
        if (User.Identity?.IsAuthenticated == true &&
            string.Equals(User.FindFirstValue(ClaimTypes.Role), "Admin", StringComparison.OrdinalIgnoreCase))
        {
            var username = User.FindFirstValue(ClaimTypes.Name);
            if (!string.IsNullOrWhiteSpace(username))
            {
                var dbUser = await _userRepository.GetByUsernameAsync(username, cancellationToken);
                return dbUser is { IsAdmin: true, IsActive: true };
            }
        }

        return false;
    }

    private bool IsOfficialEnvAdmin(UserAccount u)
    {
        if (!u.IsActive) return false;
        var envAdmins = _configuration?.GetSection("AdminBootstrap:Users").GetChildren().ToList();
        if (envAdmins is null || envAdmins.Count == 0)
            return u.IsAdmin;

        var allowedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedUsernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var adm in envAdmins)
        {
            var e = adm["Email"]?.Trim();
            var name = adm["Username"]?.Trim();
            if (!string.IsNullOrWhiteSpace(e)) allowedEmails.Add(e);
            if (!string.IsNullOrWhiteSpace(name)) allowedUsernames.Add(name);
        }

        if (allowedEmails.Count == 0 && allowedUsernames.Count == 0)
            return u.IsAdmin;

        return (!string.IsNullOrWhiteSpace(u.Email) && allowedEmails.Contains(u.Email.Trim()))
            || (!string.IsNullOrWhiteSpace(u.GoogleEmail) && allowedEmails.Contains(u.GoogleEmail.Trim()))
            || (!string.IsNullOrWhiteSpace(u.FacebookEmail) && allowedEmails.Contains(u.FacebookEmail.Trim()))
            || (!string.IsNullOrWhiteSpace(u.Username) && allowedUsernames.Contains(u.Username.Trim()));
    }

    private UserAccountResponse ToResponse(UserAccount u)
    {
        var effectiveAdmin = IsOfficialEnvAdmin(u);
        return new(
            u.Id,
            u.Username,
            u.Email,
            u.Role,
            u.PlanTier,
            u.PlanTier.ToRabbitMqPriority(),
            u.CreditBalance,
            u.PreferredTheme,
            u.PreferredLocale,
            effectiveAdmin,
            HasAdminKey: effectiveAdmin && !string.IsNullOrWhiteSpace(u.AdminKeyHash),
            AllowedScopes: u.GetScopesArray(),
            IsActive: u.IsActive,
            CreatedAtUtc: u.CreatedAtUtc,
            GoogleConnected: !string.IsNullOrWhiteSpace(u.GoogleEmail),
            GoogleEmail: u.GoogleEmail,
            FacebookConnected: !string.IsNullOrWhiteSpace(u.FacebookEmail),
            FacebookEmail: u.FacebookEmail,
            CreditRegionLocale: u.CreditRegionLocale);
    }

    private static CreditTransactionResponse ToCreditResponse(CreditTransaction t) => new(
        t.Id,
        t.Type,
        t.Amount,
        t.BalanceAfter,
        t.Reason,
        t.ExternalReference,
        t.CreatedAtUtc);
}
