using System.Security.Claims;
using System.Text.Json;
using Aplication.Billing;
using Domain.Enums;
using Domain.Repositories;
using Infrastructure.Context;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/billing")]
[Produces("application/json")]
public class BillingController : ControllerBase
{
    public const int PaidPostCancelRetentionDays = 365;

    private readonly IStripeBillingService _stripeService;
    private readonly IUserAccountRepository _userRepository;
    private readonly ICreditTransactionRepository _creditTransactionRepository;
    private readonly IPortalAdminSettingsService? _adminSettings;
    private readonly AppDbContext? _db;

    public BillingController(
        IStripeBillingService stripeService,
        IUserAccountRepository userRepository,
        ICreditTransactionRepository creditTransactionRepository,
        IPortalAdminSettingsService? adminSettings = null,
        AppDbContext? db = null)
    {
        _stripeService = stripeService;
        _userRepository = userRepository;
        _creditTransactionRepository = creditTransactionRepository;
        _adminSettings = adminSettings;
        _db = db;
    }

    public sealed record CreateCheckoutRequest(
        string OfferCode,
        string Region = "US",
        string? SuccessUrl = null,
        string? CancelUrl = null);

    public sealed record CreateCheckoutResponse(
        string SessionId,
        string CheckoutUrl,
        string OfferCode,
        BillingRegion Region,
        string Currency,
        string FormattedPrice,
        int CreditsGranted);

    // Catálogo regional (US / en-US, BR / pt-BR, LATAM / es-419) com preços PPP e tabela de custos em créditos
    [HttpGet("catalog")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(RegionalBillingCatalogDto), StatusCodes.Status200OK)]
    public ActionResult<RegionalBillingCatalogDto> GetCatalog([FromQuery] string? region = null)
    {
        var resolvedRegion = BillingRegionExtensions.ParseOrDefault(region);
        return Ok(new RegionalBillingCatalogDto(
            Region: resolvedRegion,
            Locale: resolvedRegion.ToLocale(),
            Currency: resolvedRegion.ToCurrency(),
            Provider: "Stripe",
            StripeConfigured: _stripeService.IsConfigured,
            Offers: BillingCatalog.GetOffers(resolvedRegion),
            ServiceCosts: BillingCatalog.GetServiceCosts()));
    }

    // Tabela de custos em créditos por serviço/endpoint
    [HttpGet("costs")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(IReadOnlyList<ServiceCreditCostDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ServiceCreditCostDto>> GetServiceCosts()
    {
        return Ok(BillingCatalog.GetServiceCosts());
    }

    // Limites públicos de projetos salvos e retenção da biblioteca (configuráveis pelo Admin)
    [HttpGet("limits")]
    [AllowAnonymous]
    public IActionResult GetPortalLimits()
    {
        var cfg = _adminSettings?.GetCurrent();
        var featureAccess = AdminSettingsController.BuildResolvedFeatureAccessMap(cfg?.FeaturePlanAccess);
        return Ok(new
        {
            maxProjectsFree = cfg?.MaxProjectsFree ?? 3,
            maxProjectsPaid = cfg?.MaxProjectsPaid ?? 30,
            freePlanInitialCredits = cfg?.FreePlanInitialCredits ?? 10,
            paidPostCancelRetentionDays = PaidPostCancelRetentionDays,
            featureAccess
        });
    }

    // Cria sessão de Checkout na Stripe para assinatura Paid ou pacote avulso de créditos
    [HttpPost("checkout")]
    [Authorize]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(CreateCheckoutResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<CreateCheckoutResponse>> CreateCheckout(
        [FromBody] CreateCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        var resolvedRegion = BillingRegionExtensions.ParseOrDefault(request.Region);
        var offer = BillingCatalog.FindOffer(request.OfferCode, resolvedRegion);
        if (offer is null)
            return BadRequest(new { message = $"Oferta '{request.OfferCode}' não encontrada no catálogo." });

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return NotFound(new { message = "Usuário não identificado no token." });

        var user = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (user is null)
            return NotFound(new { message = "Usuário não encontrado." });

        if (!_stripeService.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "connection_error",
                message = "Erro de conexão com o serviço de pagamento. Tente novamente em instantes.",
                offer
            });
        }

        var result = await _stripeService.CreateCheckoutSessionAsync(
            user.Id,
            user.Email,
            offer,
            request.SuccessUrl,
            request.CancelUrl,
            cancellationToken);

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.SessionId) || string.IsNullOrWhiteSpace(result.CheckoutUrl))
            return BadRequest(new { error = "connection_error", message = "Erro de conexão com o serviço de pagamento. Tente novamente em instantes." });

        return Ok(new CreateCheckoutResponse(
            result.SessionId,
            result.CheckoutUrl,
            offer.Code,
            offer.Region,
            offer.Currency,
            offer.FormattedPrice,
            offer.CreditsGranted));
    }

    // Confirmação direta pós-retorno do Checkout Stripe (idempotente com o webhook via ExternalReference)
    [HttpPost("confirm-session")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConfirmCheckoutSession(
        [FromQuery] string sessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !sessionId.StartsWith("cs_", StringComparison.Ordinal))
            return BadRequest(new { message = "Sessão de pagamento inválida." });

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return Unauthorized();

        var currentUser = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (currentUser is null)
            return NotFound();

        using var doc = await _stripeService.RetrieveCheckoutSessionAsync(sessionId, cancellationToken);
        if (doc is null)
            return BadRequest(new { error = "connection_error", message = "Não foi possível confirmar o pagamento neste momento." });

        var sessionObj = doc.RootElement;
        var paymentStatus = sessionObj.TryGetProperty("payment_status", out var statusEl) ? statusEl.GetString() : null;
        if (!string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                confirmed = false,
                paymentStatus = paymentStatus ?? "unpaid",
                creditBalance = currentUser.CreditBalance,
                planTier = currentUser.PlanTier.ToString()
            });
        }

        if (sessionObj.TryGetProperty("metadata", out var metadata) &&
            metadata.TryGetProperty("user_id", out var uEl) &&
            Guid.TryParse(uEl.GetString(), out var metaUserId) &&
            metaUserId != currentUser.Id)
        {
            return Forbid();
        }

        await HandleCheckoutCompletedAsync(sessionObj, cancellationToken);
        var refreshed = await _userRepository.GetByIdAsync(currentUser.Id, cancellationToken) ?? currentUser;

        return Ok(new
        {
            confirmed = true,
            paymentStatus = "paid",
            creditBalance = refreshed.CreditBalance,
            planTier = refreshed.PlanTier.ToString()
        });
    }

    // Webhook oficial da Stripe (validado via HMAC-SHA256 no header Stripe-Signature)
    [HttpPost("webhook")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> HandleStripeWebhook(CancellationToken cancellationToken)
    {
        if (!_stripeService.IsWebhookConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "stripe_webhook_not_configured" });

        using var reader = new StreamReader(Request.Body);
        var payload = await reader.ReadToEndAsync(cancellationToken);
        var signatureHeader = Request.Headers["Stripe-Signature"].FirstOrDefault();

        if (!_stripeService.VerifyWebhookSignature(payload, signatureHeader))
            return Unauthorized(new { error = "invalid_stripe_signature" });

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var eventType = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
        if (!root.TryGetProperty("data", out var dataEl) || !dataEl.TryGetProperty("object", out var obj))
            return BadRequest(new { error = "invalid_event_payload" });

        switch (eventType)
        {
            case "checkout.session.completed":
                await HandleCheckoutCompletedAsync(obj, cancellationToken);
                break;

            case "invoice.paid":
                await HandleInvoicePaidAsync(obj, cancellationToken);
                break;

            case "customer.subscription.deleted":
                await HandleSubscriptionDeletedAsync(obj, cancellationToken);
                break;
        }

        return Ok(new { received = true, eventType });
    }

    private async Task HandleCheckoutCompletedAsync(JsonElement sessionObj, CancellationToken cancellationToken)
    {
        var sessionId = sessionObj.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var paymentStatus = sessionObj.TryGetProperty("payment_status", out var statusEl) ? statusEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(sessionId) || !string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
            return;

        var externalRef = $"stripe_session_{sessionId}";
        if (await _creditTransactionRepository.ExistsByExternalReferenceAsync(externalRef, cancellationToken))
            return;

        if (!sessionObj.TryGetProperty("metadata", out var metadata))
            return;

        var userIdStr = metadata.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
        var creditsStr = metadata.TryGetProperty("credits", out var cEl) ? cEl.GetString() : null;
        var offerTypeStr = metadata.TryGetProperty("offer_type", out var oEl) ? oEl.GetString() : null;
        var offerCode = metadata.TryGetProperty("offer_code", out var ocEl) ? ocEl.GetString() : "stripe_checkout";
        var regionStr = metadata.TryGetProperty("region", out var rEl) ? rEl.GetString() : null;
        var paidLocale = BillingRegionExtensions.ParseOrDefault(regionStr).ToLocale();

        if (!Guid.TryParse(userIdStr, out var userId) || !int.TryParse(creditsStr, out var credits) || credits <= 0)
            return;

        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null)
            return;

        var isSubscription = string.Equals(offerTypeStr, BillingOfferType.Subscription.ToString(), StringComparison.OrdinalIgnoreCase);
        if (isSubscription && user.PlanTier != UserPlanTier.Paid)
            user.UpdatePlanTier(UserPlanTier.Paid);

        // Vincula os créditos pagos exclusivamente ao idioma/região em que o pagamento foi efetuado
        user.BindCreditRegionLocale(paidLocale);

        var txType = isSubscription ? CreditTransactionType.SubscriptionGrant : CreditTransactionType.Purchase;
        var tx = user.AddCredits(credits, txType, $"Stripe {offerCode} ({sessionId})", externalRef);

        await _userRepository.UpdateAsync(user, cancellationToken);
        await _creditTransactionRepository.AddAsync(tx, cancellationToken);
    }

    private async Task HandleInvoicePaidAsync(JsonElement invoiceObj, CancellationToken cancellationToken)
    {
        var billingReason = invoiceObj.TryGetProperty("billing_reason", out var reasonEl) ? reasonEl.GetString() : null;
        // A primeira cobrança já é creditada em checkout.session.completed; aqui tratamos renovações recorrentes
        if (!string.Equals(billingReason, "subscription_cycle", StringComparison.OrdinalIgnoreCase))
            return;

        var invoiceId = invoiceObj.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(invoiceId))
            return;

        var externalRef = $"stripe_invoice_{invoiceId}";
        if (await _creditTransactionRepository.ExistsByExternalReferenceAsync(externalRef, cancellationToken))
            return;

        if (!invoiceObj.TryGetProperty("subscription_details", out var subDetails) ||
            !subDetails.TryGetProperty("metadata", out var metadata))
            return;

        var userIdStr = metadata.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
        var creditsStr = metadata.TryGetProperty("credits", out var cEl) ? cEl.GetString() : null;
        var regionStr = metadata.TryGetProperty("region", out var rEl) ? rEl.GetString() : null;
        var paidLocale = BillingRegionExtensions.ParseOrDefault(regionStr).ToLocale();

        if (!Guid.TryParse(userIdStr, out var userId))
            return;

        var credits = int.TryParse(creditsStr, out var parsed) && parsed > 0
            ? parsed
            : UserPlanTier.Paid.DefaultInitialCredits();

        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null)
            return;

        if (user.PlanTier != UserPlanTier.Paid)
            user.UpdatePlanTier(UserPlanTier.Paid);

        user.BindCreditRegionLocale(paidLocale);

        var tx = user.AddCredits(credits, CreditTransactionType.SubscriptionGrant, $"Renovação mensal Stripe ({invoiceId})", externalRef);
        await _userRepository.UpdateAsync(user, cancellationToken);
        await _creditTransactionRepository.AddAsync(tx, cancellationToken);
    }

    private async Task HandleSubscriptionDeletedAsync(JsonElement subObj, CancellationToken cancellationToken)
    {
        if (!subObj.TryGetProperty("metadata", out var metadata))
            return;

        var userIdStr = metadata.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
        if (!Guid.TryParse(userIdStr, out var userId))
            return;

        var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
        if (user is null || user.IsAdmin)
            return;

        var wasPaid = user.PlanTier == UserPlanTier.Paid;
        user.UpdatePlanTier(UserPlanTier.Free);
        await _userRepository.UpdateAsync(user, cancellationToken);

        // Usuários pagantes que cancelam/deixam de pagar mantêm seus arquivos da biblioteca por até 1 ano (365 dias)
        if (wasPaid && _db is not null)
        {
            var graceExpiry = DateTime.UtcNow.AddDays(PaidPostCancelRetentionDays);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "UserLibraryItems" SET "ExpiresAtUtc" = {graceExpiry}, "UpdatedAtUtc" = {DateTime.UtcNow} WHERE "UserAccountId" = {user.Id} AND ("ExpiresAtUtc" IS NULL OR "ExpiresAtUtc" < {graceExpiry})""",
                cancellationToken);
        }
    }
}
