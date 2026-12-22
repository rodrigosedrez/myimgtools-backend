using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Aplication.Billing;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Infrastructure.Context;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/admin/settings")]
[Produces("application/json")]
public sealed class AdminSettingsController : ControllerBase
{
    private readonly IPortalAdminSettingsService _settingsService;
    private readonly IPortalEmailService _emailService;
    private readonly IUserAccountRepository _userRepository;
    private readonly ICreditTransactionRepository _creditRepo;
    private readonly AppDbContext _db;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public AdminSettingsController(
        IPortalAdminSettingsService settingsService,
        IPortalEmailService emailService,
        IUserAccountRepository userRepository,
        ICreditTransactionRepository creditRepo,
        AppDbContext db,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration)
    {
        _settingsService = settingsService;
        _emailService = emailService;
        _userRepository = userRepository;
        _creditRepo = creditRepo;
        _db = db;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public sealed record AiFieldOption(string Id, string Label, string PricingHint);
    public sealed record AiFieldDescriptor(
        string FieldKey,
        string Label,
        string CurrentProvider,
        IReadOnlyList<AiFieldOption> Options);

    public sealed record UpdateAiRequest(Dictionary<string, string> AiAssignments);
    public sealed record UpdateCostsRequest(Dictionary<string, int> ServiceCostOverrides);
    public sealed record OfferOverrideInput(string Region, string OfferCode, decimal DisplayAmount, int CreditsGranted);
    public sealed record UpdatePlansRequest(List<OfferOverrideInput> Offers);
    public sealed record UpdateProjectLimitsRequest(int MaxProjectsFree, int MaxProjectsPaid);
    public sealed record UpdateEmailRequest(
        string ContactEmail,
        string SenderName,
        bool AutoSendWelcomeEmail,
        string WelcomeSubject,
        string WelcomeBody,
        string PromoSubject,
        string PromoBody,
        string? SmtpHost,
        int SmtpPort,
        string? SmtpUser,
        string? SmtpPassword,
        bool SmtpUseSsl);

    public sealed record SendCampaignRequest(string? TestEmail, string? Subject, string? Body);

    public sealed record CreateTestVisitorRequest(
        string Username,
        string Email,
        string? Password,
        string PlanTier = "Free",
        int Credits = 50,
        string PreferredLocale = "pt-BR",
        bool SendWelcomeEmail = true);

    private static readonly IReadOnlyList<(string Key, string Label, AiFieldOption[] Options)> AiFieldCatalog =
    [
        ("image_generation", "Geração de Imagens, Fundos & Elementos (Flyers / Thumbnails / Social)",
        [
            new("google-gemini-image", "Google Gemini Image (gemini-2.5-flash-image)", "~US$ 0,039 / imagem"),
            new("cloudflare-flux", "Cloudflare Workers AI (FLUX.1 schnell)", "~US$ 0,004 / imagem"),
            new("fal-flux-pro", "fal.ai FLUX Pro", "~US$ 0,040 / imagem")
        ]),
        ("contextual_scene", "Criar Cenário de Estúdio com IA (Remover Fundo + Cenário)",
        [
            new("google-gemini-image", "Google Gemini Image (gemini-2.5-flash-image)", "~US$ 0,039 / cena"),
            new("cloudflare-flux", "Cloudflare Workers AI (FLUX.1 schnell)", "~US$ 0,004 / cena"),
            new("photoroom-v2", "Photoroom API v2", "~US$ 0,020 / cena")
        ]),
        ("ecommerce_product_shot", "Fotografia Comercial E-commerce IA (Modo Estúdio / Produto)",
        [
            new("local-ecommerce-engine", "Criação Local (Editor Local + 3 Variações Banner/Vertical)", "Gratuito / Infra própria ($0)"),
            new("local-white-studio", "Estúdio Branco Automático 84% (IS-Net Local + Sombra)", "~US$ 0,001 / foto"),
            new("fal-bria-product-shot", "Bria Product Shot (fal.ai · Preserva 100% do produto & rótulo)", "~US$ 0,040 / foto"),
            new("photoroom-v2-studio", "Photoroom API v2 Studio (Cenário & Sombra E-commerce)", "~US$ 0,020 / foto"),
            new("google-gemini-studio", "Google Gemini Image (Cenário Comercial IA)", "~US$ 0,039 / foto")
        ]),
        ("background_removal", "Remoção de Fundo Transparente (Recorte Neural & Nuvem)",
        [
            new("isnet-local", "IS-Net Neural Local (ONNX · Recomendado / Alta Precisão)", "~US$ 0,001 / imagem (Infra própria)"),
            new("u2net-human-local", "U²-Net Human Seg Local (ONNX · Pessoas & Retratos)", "~US$ 0,001 / imagem (Infra própria)"),
            new("u2net-local", "U²-Net Neural Local (ONNX · Uso Geral Clássico)", "~US$ 0,001 / imagem (Infra própria)"),
            new("silueta-local", "Silueta Neural Local (ONNX · Ultra Rápido / Produtos)", "~US$ 0,001 / imagem (Infra própria)"),
            new("fal-birefnet", "fal.ai BiRefNet GPU Pro (Nuvem · Máximo Detalhe)", "~US$ 0,005 / imagem"),
            new("google-gemini-bg", "Google Gemini Image (Nuvem · Recorte IA)", "~US$ 0,039 / imagem"),
            new("photoroom-v2", "Photoroom API v2 (Nuvem E-commerce)", "~US$ 0,020 / imagem")
        ]),
        ("flyer_planning", "Planejamento & Separação de Camadas com IA",
        [
            new("google-gemini-2.5-flash", "Google Gemini 2.5 Flash", "~US$ 0,0005 / plano"),
            new("cloudflare-llama-3.1", "Cloudflare Workers AI (Llama 3.1 8B)", "~US$ 0,0002 / plano"),
            new("openai-gpt-4o-mini", "OpenAI GPT-4o mini", "~US$ 0,001 / plano")
        ]),
        ("audio_tts", "Narração & Troca de Narrador (Social Mídia)",
        [
            new("elevenlabs-multilingual-v2", "ElevenLabs Multilingual v2 (Voz Neural Pro)", "~US$ 0,16 / 1.000 chars"),
            new("edge-tts-local", "Edge TTS Neural (Local)", "Gratuito")
        ]),
        ("video_generation", "Geração de Vídeo Curto com IA (Social Mídia)",
        [
            new("fal-kling-video", "Kling / Wan Video IA (fal.ai)", "~US$ 0,25–0,40 / vídeo 5s"),
            new("google-veo", "Google Veo (Vertex / Gemini)", "~US$ 0,35 / vídeo 5s")
        ]),
        ("elements_gallery", "Elementos Transparentes, Molduras & Músicas Free",
        [
            new("pixabay-transparent", "Pixabay Vetores & Ilustrações + Freesound/Jamendo", "Gratuito (0 créditos)")
        ])
    ];

    private bool IsEnvAdminMatch(string? email, string? username, string? googleEmail = null, string? facebookEmail = null)
    {
        var envAdmins = _configuration.GetSection("AdminBootstrap:Users").GetChildren().ToList();
        if (envAdmins.Count == 0)
            return false;

        var allowedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedUsernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var adm in envAdmins)
        {
            var e = adm["Email"]?.Trim();
            var u = adm["Username"]?.Trim();
            if (!string.IsNullOrWhiteSpace(e)) allowedEmails.Add(e);
            if (!string.IsNullOrWhiteSpace(u)) allowedUsernames.Add(u);
        }

        if (allowedEmails.Count == 0 && allowedUsernames.Count == 0)
            return false;

        if (!string.IsNullOrWhiteSpace(email) && allowedEmails.Contains(email.Trim())) return true;
        if (!string.IsNullOrWhiteSpace(googleEmail) && allowedEmails.Contains(googleEmail.Trim())) return true;
        if (!string.IsNullOrWhiteSpace(facebookEmail) && allowedEmails.Contains(facebookEmail.Trim())) return true;
        if (!string.IsNullOrWhiteSpace(username) && allowedUsernames.Contains(username.Trim())) return true;

        return false;
    }

    private async Task<bool> IsAdminAuthorizedAsync(CancellationToken ct)
    {
        // Somente um dos dois administradores oficiais definidos no .env (AdminBootstrap:Users) pode acessar o menu de Configurações
        if (User.Identity?.IsAuthenticated == true)
        {
            var claimName = User.FindFirstValue(ClaimTypes.Name);
            var claimEmail = User.FindFirstValue(ClaimTypes.Email);
            var claimId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            UserAccount? user = null;
            if (Guid.TryParse(claimId, out var userId))
                user = await _userRepository.GetByIdAsync(userId, ct);
            if (user is null && !string.IsNullOrWhiteSpace(claimEmail))
                user = await _userRepository.GetByEmailAsync(claimEmail, ct);
            if (user is null && !string.IsNullOrWhiteSpace(claimName))
                user = await _userRepository.GetByUsernameAsync(claimName, ct);

            if (user is not null && user.IsActive)
            {
                if (IsEnvAdminMatch(user.Email, user.Username, user.GoogleEmail, user.FacebookEmail))
                    return true;
            }
            else if (IsEnvAdminMatch(claimEmail, claimName))
            {
                return true;
            }
        }

        return false;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetSettings(CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var cfg = _settingsService.GetCurrent();

        var aiFields = AiFieldCatalog.Select(f =>
        {
            var current = cfg.AiAssignments.TryGetValue(f.Key, out var sel) && !string.IsNullOrWhiteSpace(sel)
                ? sel
                : f.Options[0].Id;
            return new AiFieldDescriptor(f.Key, f.Label, current, f.Options);
        }).ToList();

        var offersByRegion = new Dictionary<string, IReadOnlyList<BillingOfferDto>>
        {
            ["BR"] = BillingCatalog.GetOffers(BillingRegion.BR),
            ["US"] = BillingCatalog.GetOffers(BillingRegion.US),
            ["LATAM"] = BillingCatalog.GetOffers(BillingRegion.LATAM)
        };

        return Ok(new
        {
            aiFields,
            serviceCosts = BillingCatalog.GetServiceCosts(),
            offersByRegion,
            projectLimits = new
            {
                maxProjectsFree = cfg.MaxProjectsFree,
                maxProjectsPaid = cfg.MaxProjectsPaid,
                paidPostCancelRetentionDays = BillingController.PaidPostCancelRetentionDays
            },
            email = new
            {
                cfg.Email.ContactEmail,
                cfg.Email.SenderName,
                cfg.Email.AutoSendWelcomeEmail,
                cfg.Email.WelcomeSubject,
                cfg.Email.WelcomeBody,
                cfg.Email.PromoSubject,
                cfg.Email.PromoBody,
                cfg.Email.SmtpHost,
                cfg.Email.SmtpPort,
                cfg.Email.SmtpUser,
                hasSmtpPassword = !string.IsNullOrWhiteSpace(cfg.Email.SmtpPassword),
                cfg.Email.SmtpUseSsl,
                smtpConfigured = _emailService.IsSmtpConfigured()
            }
        });
    }

    [HttpPut("ai")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdateAiSettings([FromBody] UpdateAiRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        await _settingsService.UpdateAsync(cfg =>
        {
            if (request.AiAssignments is not null)
            {
                foreach (var kv in request.AiAssignments)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        cfg.AiAssignments[kv.Key.Trim()] = kv.Value.Trim();
                }
            }
        }, ct);

        return Ok(new { saved = true, message = "Configurações de IA atualizadas com sucesso!" });
    }

    [HttpPut("costs")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdateServiceCosts([FromBody] UpdateCostsRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        await _settingsService.UpdateAsync(cfg =>
        {
            if (request.ServiceCostOverrides is not null)
            {
                foreach (var kv in request.ServiceCostOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value >= 0)
                        cfg.ServiceCostOverrides[kv.Key.Trim()] = kv.Value;
                }
            }
        }, ct);

        return Ok(new { saved = true, serviceCosts = BillingCatalog.GetServiceCosts() });
    }

    [HttpPut("plans")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdatePlans([FromBody] UpdatePlansRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        await _settingsService.UpdateAsync(cfg =>
        {
            if (request.Offers is not null)
            {
                foreach (var ov in request.Offers)
                {
                    if (string.IsNullOrWhiteSpace(ov.Region) || string.IsNullOrWhiteSpace(ov.OfferCode)) continue;
                    if (ov.DisplayAmount <= 0 || ov.CreditsGranted <= 0) continue;
                    var key = $"{ov.Region.Trim().ToUpperInvariant()}:{ov.OfferCode.Trim()}";
                    cfg.OfferOverrides[key] = new BillingCatalog.OfferPriceOverride(ov.DisplayAmount, ov.CreditsGranted);
                }
            }
        }, ct);

        return Ok(new
        {
            saved = true,
            offersByRegion = new Dictionary<string, IReadOnlyList<BillingOfferDto>>
            {
                ["BR"] = BillingCatalog.GetOffers(BillingRegion.BR),
                ["US"] = BillingCatalog.GetOffers(BillingRegion.US),
                ["LATAM"] = BillingCatalog.GetOffers(BillingRegion.LATAM)
            }
        });
    }

    [HttpPut("project-limits")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdateProjectLimits([FromBody] UpdateProjectLimitsRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var freeMax = Math.Clamp(request.MaxProjectsFree, 1, 500);
        var paidMax = Math.Clamp(request.MaxProjectsPaid, freeMax, 5000);

        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.MaxProjectsFree = freeMax;
            cfg.MaxProjectsPaid = paidMax;
        }, ct);

        return Ok(new
        {
            saved = true,
            maxProjectsFree = freeMax,
            maxProjectsPaid = paidMax,
            message = "Limites de projetos atualizados com sucesso."
        });
    }

    [HttpPut("email")]
    [AllowAnonymous]
    public async Task<IActionResult> UpdateEmailSettings([FromBody] UpdateEmailRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.Email.ContactEmail = (request.ContactEmail ?? "contact@myimgtools.net").Trim();
            cfg.Email.SenderName = string.IsNullOrWhiteSpace(request.SenderName) ? "MyImgTools" : request.SenderName.Trim();
            cfg.Email.AutoSendWelcomeEmail = request.AutoSendWelcomeEmail;
            cfg.Email.WelcomeSubject = request.WelcomeSubject ?? cfg.Email.WelcomeSubject;
            cfg.Email.WelcomeBody = request.WelcomeBody ?? cfg.Email.WelcomeBody;
            cfg.Email.PromoSubject = request.PromoSubject ?? cfg.Email.PromoSubject;
            cfg.Email.PromoBody = request.PromoBody ?? cfg.Email.PromoBody;
            cfg.Email.SmtpHost = (request.SmtpHost ?? string.Empty).Trim();
            cfg.Email.SmtpPort = request.SmtpPort > 0 ? request.SmtpPort : 587;
            cfg.Email.SmtpUser = (request.SmtpUser ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(request.SmtpPassword))
                cfg.Email.SmtpPassword = request.SmtpPassword;
            cfg.Email.SmtpUseSsl = request.SmtpUseSsl;
        }, ct);

        return Ok(new { saved = true, smtpConfigured = _emailService.IsSmtpConfigured() });
    }

    [HttpPost("email/send-campaign")]
    [AllowAnonymous]
    public async Task<IActionResult> SendCampaign([FromBody] SendCampaignRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var cfg = _settingsService.GetCurrent().Email;
        var subject = string.IsNullOrWhiteSpace(request.Subject) ? cfg.PromoSubject : request.Subject.Trim();
        var bodyTemplate = string.IsNullOrWhiteSpace(request.Body) ? cfg.PromoBody : request.Body;

        if (!string.IsNullOrWhiteSpace(request.TestEmail))
        {
            var body = bodyTemplate
                .Replace("{{username}}", "Visitante Teste")
                .Replace("{{contactEmail}}", cfg.ContactEmail);
            var res = await _emailService.SendEmailAsync(request.TestEmail.Trim(), subject, body, ct);
            return Ok(new
            {
                sentCount = res.Succeeded ? 1 : 0,
                failedCount = res.Succeeded ? 0 : 1,
                smtpConfigured = res.SmtpConfigured,
                message = res.Message
            });
        }

        var users = (await _userRepository.GetAllAsync(ct))
            .Where(u => u.IsActive && !string.IsNullOrWhiteSpace(u.Email))
            .ToList();

        int sent = 0, failed = 0;
        string? lastMsg = null;
        foreach (var u in users)
        {
            var body = bodyTemplate
                .Replace("{{username}}", u.Username)
                .Replace("{{contactEmail}}", cfg.ContactEmail);
            var res = await _emailService.SendEmailAsync(u.Email, subject, body, ct);
            if (res.Succeeded) sent++;
            else
            {
                failed++;
                lastMsg = res.Message;
                if (!res.SmtpConfigured) break;
            }
        }

        return Ok(new
        {
            totalTargets = users.Count,
            sentCount = sent,
            failedCount = failed,
            smtpConfigured = _emailService.IsSmtpConfigured(),
            message = lastMsg ?? $"Campanha enviada para {sent} usuário(s)."
        });
    }

    [HttpPost("test-visitor")]
    [AllowAnonymous]
    public async Task<IActionResult> CreateTestVisitor([FromBody] CreateTestVisitorRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var username = (request.Username ?? string.Empty).Trim();
        var email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
        if (username.Length < 3 || !email.Contains('@'))
            return BadRequest(new { message = "Informe um nome de usuário (mín. 3 chars) e um e-mail válido." });

        if (await _userRepository.GetByUsernameAsync(username, ct) is not null)
            return Conflict(new { message = $"Usuário '{username}' já existe." });

        if (await _userRepository.GetByEmailAsync(email, ct) is not null)
            return Conflict(new { message = $"E-mail '{email}' já está cadastrado." });

        var plainPassword = string.IsNullOrWhiteSpace(request.Password)
            ? GenerateReadablePassword()
            : request.Password.Trim();

        var plan = string.Equals(request.PlanTier, "Paid", StringComparison.OrdinalIgnoreCase)
            ? UserPlanTier.Paid
            : UserPlanTier.Free;
        var credits = Math.Clamp(request.Credits, 0, 100000);

        var account = new UserAccount(
            username: username,
            email: email,
            passwordHash: PasswordHasher.Hash(plainPassword),
            isAdmin: false,
            allowedScopes: string.Join(' ', OAuth2Scopes.StandardUserScopes),
            adminKeyHash: null,
            planTier: plan,
            initialCredits: credits);

        var normalizedLocale = request.PreferredLocale is "en-US" or "pt-BR" or "es-419"
            ? request.PreferredLocale
            : "pt-BR";
        account.UpdatePreferences("dark", normalizedLocale);
        await _userRepository.AddAsync(account, ct);

        if (credits > 0)
        {
            await _creditRepo.AddAsync(new CreditTransaction(
                account.Id,
                CreditTransactionType.AdminAdjustment,
                credits,
                account.CreditBalance,
                $"Visitante de teste cadastrado pelo Admin ({plan})"), ct);
        }

        EmailSendResult? emailResult = null;
        if (request.SendWelcomeEmail)
        {
            emailResult = await _emailService.SendWelcomeEmailAsync(email, username, ct);
        }

        return Ok(new
        {
            id = account.Id,
            username = account.Username,
            email = account.Email,
            generatedPassword = plainPassword,
            planTier = account.PlanTier.ToString(),
            creditBalance = account.CreditBalance,
            preferredLocale = account.PreferredLocale,
            welcomeEmailSent = emailResult?.Succeeded ?? false,
            welcomeEmailNote = emailResult?.Message
        });
    }

    [HttpGet("overview")]
    [AllowAnonymous]
    public async Task<IActionResult> GetOverview(CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var users = (await _userRepository.GetAllAsync(ct)).ToList();
        var totalUsers = users.Count;
        var activeUsers = users.Count(u => u.IsActive);

        var byPlan = users
            .GroupBy(u => u.IsAdmin ? "Admin" : u.PlanTier.ToString())
            .Select(g => new { plan = g.Key, count = g.Count(), totalCredits = g.Sum(x => x.CreditBalance) })
            .OrderByDescending(x => x.count)
            .ToList();

        var byCountry = users
            .GroupBy(u => MapLocaleToCountry(u.PreferredLocale))
            .Select(g => new { country = g.Key.Country, locale = g.Key.Locale, flag = g.Key.Flag, count = g.Count() })
            .OrderByDescending(x => x.count)
            .ToList();

        var recentUsers = users
            .OrderByDescending(u => u.CreatedAtUtc)
            .Take(25)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.Email,
                planTier = u.IsAdmin ? "Admin" : u.PlanTier.ToString(),
                u.CreditBalance,
                u.PreferredLocale,
                country = MapLocaleToCountry(u.PreferredLocale).Country,
                u.IsActive,
                u.CreatedAtUtc
            })
            .ToList();

        // Controle Financeiro real a partir do ledger de transações no PostgreSQL
        var allTx = await _db.CreditTransactions.AsNoTracking().ToListAsync(ct);
        var creditsPurchased = allTx.Where(t => t.Type == CreditTransactionType.Purchase || t.Type == CreditTransactionType.SubscriptionGrant).Sum(t => t.Amount);
        var creditsConsumed = allTx.Where(t => t.Type == CreditTransactionType.Consumption).Sum(t => Math.Abs(t.Amount));
        var creditsGrantedFreeOrAdmin = allTx.Where(t => t.Type == CreditTransactionType.InitialGrant || t.Type == CreditTransactionType.AdminAdjustment).Sum(t => t.Amount);
        var totalCreditsOutstanding = users.Sum(u => u.CreditBalance);

        // Estimativa financeira conservadora baseada no preço médio líquido do crédito (R$ 0,076 / crédito no BR)
        const decimal avgNetRevPerCreditBrl = 0.076m;
        const decimal avgApiCostPerConsumedCreditBrl = 0.032m; // mix entre CPU local (R$0,002) e APIs pagas (Gemini/ElevenLabs)
        var estGrossRevenueBrl = Math.Round(creditsPurchased * 0.080m, 2);
        var estStripeFeesBrl = Math.Round(estGrossRevenueBrl * 0.042m, 2);
        var estNetRevenueBrl = Math.Round(creditsPurchased * avgNetRevPerCreditBrl, 2);
        var estApiCostBrl = Math.Round(creditsConsumed * avgApiCostPerConsumedCreditBrl, 2);
        var estNetProfitBrl = Math.Round(estNetRevenueBrl - estApiCostBrl, 2);

        // Consulta ao vivo nas APIs pagas (ElevenLabs + Stripe) em paralelo
        var elevenTask = ProbeElevenLabsLiveAsync(ct);
        var stripeTask = ProbeStripeBalanceLiveAsync(ct);
        await Task.WhenAll(elevenTask, stripeTask);

        var elevenLive = elevenTask.Result;
        var stripeLive = stripeTask.Result;

        var apis = new object[]
        {
            new
            {
                name = "Google Gemini API (Imagem & Planejamento)",
                category = "Paga (Pay-as-you-go)",
                configured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")),
                unitCost = "~US$ 0,039 / imagem (~R$ 0,22)",
                liveUsage = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
                    ? "Chave ativa · cobrança por imagem no Google AI Studio"
                    : "Chave GEMINI_API_KEY pendente no .env (usando fallback Cloudflare FLUX)"
            },
            new
            {
                name = "ElevenLabs API (Narração Neural TTS)",
                category = "Paga (Assinatura / Caracteres)",
                configured = elevenLive.Configured,
                unitCost = "~US$ 0,16 / 1.000 caracteres (~R$ 0,11 a R$ 0,23 / áudio)",
                liveUsage = elevenLive.LiveSummary
            },
            new
            {
                name = "Stripe Payments (Checkout Cartão & Pix)",
                category = "Gateway Pagamento",
                configured = stripeLive.Configured,
                unitCost = "BR: ~3,99% + R$ 0,39 | Internacional: ~2,9% + US$ 0,30",
                liveUsage = stripeLive.LiveSummary
            },
            new
            {
                name = "Cloudflare Workers AI (FLUX.1 / Llama 3.1)",
                category = "Paga / Free Tier",
                configured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDFLARE_AI_API_TOKEN")),
                unitCost = "~US$ 0,004 / imagem (~R$ 0,02)",
                liveUsage = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOUDFLARE_AI_API_TOKEN"))
                    ? "Conectado (Fallback rápido de geração)"
                    : "Não configurado"
            },
            new
            {
                name = "Cloudflare R2 Object Storage",
                category = "Paga (Armazenamento)",
                configured = !string.IsNullOrWhiteSpace(_configuration["Storage:S3:AccessKey"]) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("R2_ACCESS_KEY_ID")),
                unitCost = "US$ 0,015 / GB-mês · Egress R$ 0,00 (Grátis)",
                liveUsage = "Download direto do R2 sem custo de banda"
            },
            new
            {
                name = "BiRefNet Neural Engine (Hetzner Local)",
                category = "Infraestrutura Própria",
                configured = true,
                unitCost = "~R$ 0,005 / recorte (incluído no servidor Hetzner)",
                liveUsage = "Operacional no container neural-engine"
            },
            new
            {
                name = "Pixabay API (Elementos Transparentes & Molduras)",
                category = "Gratuita",
                configured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PIXABAY_API_KEY")),
                unitCost = "US$ 0,00 (Grátis)",
                liveUsage = "Conectada para vetores e ilustrações transparentes"
            },
            new
            {
                name = "Freesound & Jamendo APIs (Músicas Free)",
                category = "Gratuita",
                configured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JAMENDO_CLIENT_ID")),
                unitCost = "US$ 0,00 (Grátis)",
                liveUsage = "Trilhas livres para Social Mídia"
            }
        };

        return Ok(new
        {
            users = new
            {
                totalUsers,
                activeUsers,
                byPlan,
                byCountry,
                recentUsers
            },
            finance = new
            {
                creditsPurchased,
                creditsConsumed,
                creditsGrantedFreeOrAdmin,
                totalCreditsOutstanding,
                estGrossRevenueBrl,
                estStripeFeesBrl,
                estNetRevenueBrl,
                estApiCostBrl,
                estNetProfitBrl,
                stripeLiveBalance = stripeLive.LiveSummary
            },
            apis
        });
    }

    private async Task<(bool Configured, string LiveSummary)> ProbeElevenLabsLiveAsync(CancellationToken ct)
    {
        var key = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
            return (false, "Chave ELEVENLABS_API_KEY não configurada");

        try
        {
            var client = _httpClientFactory.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/user/subscription");
            req.Headers.Add("xi-api-key", key.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (true, $"Chave ativa (consulta de assinatura retornou HTTP {(int)resp.StatusCode})");

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tier = root.TryGetProperty("tier", out var tEl) ? tEl.GetString() : "N/A";
            var used = root.TryGetProperty("character_count", out var uEl) ? uEl.GetInt64() : 0;
            var limit = root.TryGetProperty("character_limit", out var lEl) ? lEl.GetInt64() : 0;
            return (true, $"Plano ElevenLabs: {tier} · Uso atual: {used:N0} / {limit:N0} caracteres");
        }
        catch
        {
            return (true, "Chave ativa (tempo limite ao consultar cota ao vivo)");
        }
    }

    private async Task<(bool Configured, string LiveSummary)> ProbeStripeBalanceLiveAsync(CancellationToken ct)
    {
        var key = _configuration["Stripe:SecretKey"] ?? Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(key))
            return (false, "Chave STRIPE_SECRET_KEY não configurada");

        try
        {
            var client = _httpClientFactory.CreateClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.stripe.com/v1/balance");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (true, $"Conectado (HTTP {(int)resp.StatusCode} ao ler saldo)");

            var json = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);
            var parts = new List<string>();
            if (doc.RootElement.TryGetProperty("available", out var avail) && avail.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in avail.EnumerateArray())
                {
                    var amt = (a.TryGetProperty("amount", out var am) ? am.GetInt64() : 0) / 100m;
                    var cur = (a.TryGetProperty("currency", out var c) ? c.GetString() : "brl")?.ToUpperInvariant();
                    parts.Add($"Disponível: {cur} {amt:N2}");
                }
            }
            if (doc.RootElement.TryGetProperty("pending", out var pend) && pend.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pend.EnumerateArray())
                {
                    var amt = (p.TryGetProperty("amount", out var am) ? am.GetInt64() : 0) / 100m;
                    var cur = (p.TryGetProperty("currency", out var c) ? c.GetString() : "brl")?.ToUpperInvariant();
                    if (amt != 0) parts.Add($"Pendente: {cur} {amt:N2}");
                }
            }
            var mode = key.Trim().StartsWith("sk_test_", StringComparison.OrdinalIgnoreCase) ? "[MODO TESTE]" : "[PRODUÇÃO]";
            return (true, $"{mode} " + (parts.Count > 0 ? string.Join(" · ", parts) : "Saldo zerado"));
        }
        catch
        {
            return (true, "Chave ativa (tempo limite ao consultar saldo Stripe)");
        }
    }

    private static (string Country, string Locale, string Flag) MapLocaleToCountry(string? locale)
    {
        var l = (locale ?? "pt-BR").Trim().ToLowerInvariant();
        if (l.StartsWith("pt")) return ("Brasil", "pt-BR", "🇧🇷");
        if (l.StartsWith("es")) return ("América Latina / Espanha", "es-419", "🌎");
        if (l.StartsWith("en")) return ("EUA / Global", "en-US", "🇺🇸");
        return ("Outros", locale ?? "other", "🌍");
    }

    private static string GenerateReadablePassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#";
        var bytes = RandomNumberGenerator.GetBytes(12);
        var result = new char[12];
        for (int i = 0; i < 12; i++)
            result[i] = chars[bytes[i] % chars.Length];
        return new string(result);
    }
}
