using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aplication.Billing;
using Aplication.Caching;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using Domain.ValueObjects;
using Infrastructure.Context;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MainApi.Controllers;

[ApiController]
[Authorize]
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
    private readonly IOAuthTokenService _tokenService;
    private readonly OAuth2Options _oauthOptions;
    private readonly IRedisCacheService? _cache;
    private readonly IPromoCodeService _promoService;

    public AdminSettingsController(
        IPortalAdminSettingsService settingsService,
        IPortalEmailService emailService,
        IUserAccountRepository userRepository,
        ICreditTransactionRepository creditRepo,
        AppDbContext db,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IOAuthTokenService tokenService,
        IOptions<OAuth2Options> oauthOptions,
        IPromoCodeService promoService,
        IRedisCacheService? cache = null)
    {
        _settingsService = settingsService;
        _emailService = emailService;
        _userRepository = userRepository;
        _creditRepo = creditRepo;
        _db = db;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _tokenService = tokenService;
        _oauthOptions = oauthOptions.Value;
        _promoService = promoService;
        _cache = cache;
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
    public sealed record UpdateProjectLimitsRequest(
        int MaxProjectsFree,
        int MaxProjectsPaid,
        int? FreePlanInitialCredits = null,
        bool ApplyToExistingFreeAccounts = false);
    public sealed record FeatureAccessItemDto(
        string FeatureKey,
        string TabKey,
        string TabName,
        string TabIcon,
        string Label,
        string Description,
        string CurrentPlan);
    public sealed record UpdateFeatureAccessRequest(Dictionary<string, string> FeaturePlanAccess);
    public sealed record CreatePromoCodeRequest(
        string Code,
        string InfluencerName,
        int CreditsAmount = 50,
        int? MaxRedemptions = null,
        DateTime? ExpiresAtUtc = null);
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
        bool SmtpUseSsl,
        string? DeliveryProvider = null,
        string? WelcomeFromEmail = null,
        string? PromoFromEmail = null,
        string? ForwardingDestinationEmail = null,
        string? CloudflareAccountId = null,
        string? CloudflareEmailApiToken = null,
        string? WelcomeSubjectPtBr = null,
        string? WelcomeBodyPtBr = null,
        string? WelcomeSubjectEnUs = null,
        string? WelcomeBodyEnUs = null,
        string? WelcomeSubjectEs419 = null,
        string? WelcomeBodyEs419 = null,
        string? PromoSubjectPtBr = null,
        string? PromoBodyPtBr = null,
        string? PromoSubjectEnUs = null,
        string? PromoBodyEnUs = null,
        string? PromoSubjectEs419 = null,
        string? PromoBodyEs419 = null);

    public sealed record GenerateAiEmailRequest(
        string? Goal,
        string? Locale,
        string? Tone,
        string? Prompt);

    public sealed record SendCampaignRequest(
        string? TestEmail,
        string? Subject,
        string? Body,
        string? Locale = null,
        string? SubjectPtBr = null,
        string? BodyPtBr = null,
        string? SubjectEnUs = null,
        string? BodyEnUs = null,
        string? SubjectEs419 = null,
        string? BodyEs419 = null);

    public sealed record CreateTestVisitorRequest(
        string Username,
        string Email,
        string? Password,
        string PlanTier = "Free",
        int Credits = 50,
        string PreferredLocale = "pt-BR",
        bool SendWelcomeEmail = true);

    public sealed record UpdateTestVisitorRequest(
        string? Username = null,
        string? Email = null,
        string? PlanTier = null,
        string? PreferredLocale = null,
        bool? IsActive = null,
        string? NewPassword = null);

    public sealed record AddVisitorCreditsRequest(
        int Amount,
        string? Reason = null);

    public sealed record AddEcommercePortalRequest(
        string Name,
        string Platform = "Custom",
        string? ReferenceUrl = null,
        string? Notes = null,
        bool CreateStarterPresets = true);

    public sealed record RunEcommerceCollectorRequest(Guid? PortalId = null);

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

    private static readonly IReadOnlyList<(string Key, string TabKey, string TabName, string TabIcon, string Label, string Description, string DefaultPlan)> FeatureAccessCatalog =
    [
        // Troca de Formato
        ("formats.single", "formatos", "Troca de Formato", "🔄", "Conversão individual de imagem", "Converter 1 imagem entre PNG, JPG, WebP, AVIF, ICO, GIF, TIFF, BMP e TGA.", "Free"),
        ("formats.batch_zip", "formatos", "Troca de Formato", "🔄", "Pacote multi-formato (ZIP)", "Converter 1 imagem para vários formatos ao mesmo tempo em um único ZIP.", "Free"),
        ("formats.multi_files_15", "formatos", "Troca de Formato", "🔄", "Múltiplos arquivos (até 15 em ZIP)", "Converter até 15 arquivos simultaneamente para o formato escolhido.", "Free"),
        ("formats.multi_files_30", "formatos", "Troca de Formato", "🔄", "Múltiplos arquivos (16 a 30 em ZIP)", "Converter de 16 até 30 arquivos simultaneamente em um único ZIP.", "Paid"),

        // E-commerce
        ("ecommerce.single", "ecommerce", "E-commerce", "🛒", "Otimização individual de produto", "Ajustar 1 imagem no formato exato de marketplace com controle de fundo.", "Free"),
        ("ecommerce.pack_zip", "ecommerce", "E-commerce", "🛒", "Pacote completo ZIP (com 3 variações Banner/Vertical)", "Gerar todos os tamanhos do marketplace com seleção das 3 variações.", "Free"),
        ("ecommerce.custom_bg", "ecommerce", "E-commerce", "🛒", "Manipulação de fundo (Contextual, Sólido e Upload)", "Trocar e pré-visualizar o fundo do produto antes de gerar o pacote.", "Free"),

        // Recorte
        ("crop.precision", "recorte", "Recorte", "✂️", "Recorte preciso de 4 bordas com réguas", "Corte simultâneo com réguas interativas, proporção e redimensionamento.", "Free"),

        // IA Studio
        ("ia.remove_bg", "ia-studio", "IA Studio", "✨", "Remover fundo transparente com IA", "Recorte neural com transparência real para produtos, pessoas e logos.", "Free"),
        ("ia.contextual_scene", "ia-studio", "IA Studio", "✨", "Criar cenário de estúdio com IA (Google)", "Recorte automático combinado com cenário comercial gerado por IA.", "Free"),

        // Thumbnails
        ("thumbnails.editor", "thumbnails", "Thumbnails", "🎬", "Editor de Thumbnails em camadas", "Criar capas para YouTube, Reels e Shorts com textos, formas e imagens.", "Free"),
        ("thumbnails.ai_image", "thumbnails", "Thumbnails", "🎬", "Gerar fundo / camada com IA (Google)", "Gerar imagens ou elementos por texto com IA do Google dentro de Thumbnails.", "Free"),
        ("thumbnails.video_frame", "thumbnails", "Thumbnails", "🎬", "Extrair capa de vídeo (frame HD)", "Capturar frame em alta resolução diretamente de um vídeo enviado.", "Free"),

        // Flyers
        ("flyers.create", "flyers", "Flyers", "🎨", "Criar e finalizar Flyer em camadas", "Montar e exportar flyers profissionais com fontes, formas e molduras.", "Free"),
        ("flyers.ai_background", "flyers", "Flyers", "🎨", "Gerar fundo de Flyer com IA (Google)", "Criar fundos exclusivos por descrição usando Google Gemini.", "Free"),
        ("flyers.ai_layer", "flyers", "Flyers", "🎨", "Gerar camada / elemento com IA (Google)", "Criar elementos e imagens em camadas usando Google Gemini.", "Free"),
        ("flyers.remove_bg", "flyers", "Flyers", "🎨", "Remover fundo de camada com IA", "Recortar automaticamente o fundo de qualquer imagem dentro do Flyer.", "Free"),

        // Social Mídia
        ("social.editor", "social-midia", "Social Mídia", "📱", "Editor de posts & vídeo em camadas", "Criar posts, Reels e Stories com camadas, textos, elementos e linha do tempo.", "Free"),
        ("social.ai_tts", "social-midia", "Social Mídia", "📱", "Narração de áudio com IA (Texto para Fala)", "Gerar narração neural com múltiplos narradores (ElevenLabs).", "Paid"),
        ("social.ai_voice_swap", "social-midia", "Social Mídia", "📱", "Troca de narrador com IA", "Regravar o mesmo roteiro alternando o narrador na edição de áudio.", "Paid"),
        ("social.ai_video", "social-midia", "Social Mídia", "📱", "Geração de vídeo curto com IA", "Gerar clipes curtos por texto com IA para compor Reels/TikTok.", "Paid"),
        ("social.free_music", "social-midia", "Social Mídia", "📱", "Músicas livres, upload com recorte e gravação", "Usar trilhas gratuitas, recortar músicas > 1 min e gravar voz própria.", "Free"),

        // Biblioteca & Projetos
        ("library.save_projects", "biblioteca", "Biblioteca & Projetos", "📚", "Salvar e carregar projetos editáveis", "Salvar progresso de Flyers, Thumbnails e Social Mídia para continuar depois.", "Free"),
        ("library.stream_player", "biblioteca", "Biblioteca & Projetos", "📚", "Pré-visualização e player interno na Biblioteca", "Reproduzir áudios e vídeos direto na Biblioteca antes de baixar.", "Free")
    ];

    public static Dictionary<string, string> BuildResolvedFeatureAccessMap(IReadOnlyDictionary<string, string>? overrides)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in FeatureAccessCatalog)
        {
            if (overrides is not null &&
                overrides.TryGetValue(item.Key, out var sel) &&
                (string.Equals(sel, "Free", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(sel, "Paid", StringComparison.OrdinalIgnoreCase)))
            {
                map[item.Key] = string.Equals(sel, "Paid", StringComparison.OrdinalIgnoreCase) ? "Paid" : "Free";
            }
            else
            {
                map[item.Key] = item.DefaultPlan;
            }
        }
        return map;
    }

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
        // Somente um dos administradores oficiais definidos no .env (AdminBootstrap:Users),
        // autenticado via JWT válido e com conta ativa no PostgreSQL, pode acessar Configurações.
        if (User.Identity?.IsAuthenticated != true)
            return false;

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

        if (user is null || !user.IsActive)
            return false;

        return IsEnvAdminMatch(user.Email, user.Username, user.GoogleEmail, user.FacebookEmail);
    }

    [HttpGet]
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
            featureAccess = FeatureAccessCatalog.Select(f =>
            {
                var current = cfg.FeaturePlanAccess is not null &&
                              cfg.FeaturePlanAccess.TryGetValue(f.Key, out var ov) &&
                              (string.Equals(ov, "Free", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(ov, "Paid", StringComparison.OrdinalIgnoreCase))
                    ? (string.Equals(ov, "Paid", StringComparison.OrdinalIgnoreCase) ? "Paid" : "Free")
                    : f.DefaultPlan;
                return new FeatureAccessItemDto(f.Key, f.TabKey, f.TabName, f.TabIcon, f.Label, f.Description, current);
            }).ToList(),
            projectLimits = new
            {
                maxProjectsFree = cfg.MaxProjectsFree,
                maxProjectsPaid = cfg.MaxProjectsPaid,
                freePlanInitialCredits = cfg.FreePlanInitialCredits,
                paidPostCancelRetentionDays = BillingController.PaidPostCancelRetentionDays
            },
            email = new
            {
                cfg.Email.DeliveryProvider,
                cfg.Email.ContactEmail,
                cfg.Email.WelcomeFromEmail,
                cfg.Email.PromoFromEmail,
                cfg.Email.ForwardingDestinationEmail,
                cfg.Email.SenderName,
                cfg.Email.AutoSendWelcomeEmail,
                cfg.Email.WelcomeSubject,
                cfg.Email.WelcomeBody,
                cfg.Email.WelcomeSubjectPtBr,
                cfg.Email.WelcomeBodyPtBr,
                cfg.Email.WelcomeSubjectEnUs,
                cfg.Email.WelcomeBodyEnUs,
                cfg.Email.WelcomeSubjectEs419,
                cfg.Email.WelcomeBodyEs419,
                cfg.Email.PromoSubject,
                cfg.Email.PromoBody,
                cfg.Email.PromoSubjectPtBr,
                cfg.Email.PromoBodyPtBr,
                cfg.Email.PromoSubjectEnUs,
                cfg.Email.PromoBodyEnUs,
                cfg.Email.PromoSubjectEs419,
                cfg.Email.PromoBodyEs419,
                cfg.Email.SmtpHost,
                cfg.Email.SmtpPort,
                cfg.Email.SmtpUser,
                hasSmtpPassword = !string.IsNullOrWhiteSpace(cfg.Email.SmtpPassword),
                cfg.Email.SmtpUseSsl,
                cfg.Email.CloudflareAccountId,
                hasCloudflareEmailToken = !string.IsNullOrWhiteSpace(cfg.Email.CloudflareEmailApiToken),
                smtpConfigured = _emailService.IsSmtpConfigured()
            }
        });
    }

    [HttpPut("ai")]
    public async Task<IActionResult> UpdateAiSettings([FromBody] UpdateAiRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var allowedByField = AiFieldCatalog.ToDictionary(
            f => f.Key,
            f => f.Options.Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);

        await _settingsService.UpdateAsync(cfg =>
        {
            if (request.AiAssignments is not null)
            {
                foreach (var kv in request.AiAssignments)
                {
                    var key = kv.Key?.Trim();
                    var val = kv.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(key) &&
                        !string.IsNullOrWhiteSpace(val) &&
                        allowedByField.TryGetValue(key, out var validOptions) &&
                        validOptions.Contains(val))
                    {
                        cfg.AiAssignments[key] = val;
                    }
                }
            }
        }, ct);

        return Ok(new { saved = true, message = "Configurações de IA atualizadas com sucesso!" });
    }

    [HttpPut("costs")]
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
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is >= 0 and <= 10000)
                        cfg.ServiceCostOverrides[kv.Key.Trim()] = kv.Value;
                }
            }
        }, ct);

        return Ok(new { saved = true, serviceCosts = BillingCatalog.GetServiceCosts() });
    }

    [HttpPut("plans")]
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
                    if (ov.DisplayAmount <= 0 || ov.DisplayAmount > 100000m || ov.CreditsGranted <= 0 || ov.CreditsGranted > 1000000) continue;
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
    public async Task<IActionResult> UpdateProjectLimits([FromBody] UpdateProjectLimitsRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var freeMax = Math.Clamp(request.MaxProjectsFree, 1, 500);
        var paidMax = Math.Clamp(request.MaxProjectsPaid, freeMax, 5000);
        var currentFreeCredits = _settingsService.GetCurrent().FreePlanInitialCredits;
        var nextFreeCredits = request.FreePlanInitialCredits.HasValue
            ? Math.Clamp(request.FreePlanInitialCredits.Value, 0, 10000)
            : currentFreeCredits;

        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.MaxProjectsFree = freeMax;
            cfg.MaxProjectsPaid = paidMax;
            cfg.FreePlanInitialCredits = nextFreeCredits;
        }, ct);

        int updatedAccounts = 0;
        if (request.ApplyToExistingFreeAccounts && request.FreePlanInitialCredits.HasValue)
        {
            var paidBuyerIds = await _db.CreditTransactions
                .AsNoTracking()
                .Where(t => t.Type == CreditTransactionType.Purchase || t.Type == CreditTransactionType.SubscriptionGrant)
                .Select(t => t.UserAccountId)
                .Distinct()
                .ToListAsync(ct);
            var paidSet = paidBuyerIds.ToHashSet();

            var freeAccounts = await _db.UserAccounts
                .Where(u => u.IsActive && !u.IsAdmin && u.PlanTier == UserPlanTier.Free)
                .ToListAsync(ct);

            foreach (var acc in freeAccounts)
            {
                if (IsEnvAdminMatch(acc.Email, acc.Username, acc.GoogleEmail, acc.FacebookEmail)) continue;
                if (paidSet.Contains(acc.Id)) continue;

                var diff = nextFreeCredits - acc.CreditBalance;
                if (diff == 0) continue;

                CreditTransaction tx;
                if (diff > 0)
                {
                    tx = acc.AddCredits(diff, CreditTransactionType.AdminAdjustment, $"Ajuste global de créditos do Plano Free ({nextFreeCredits} créditos)");
                }
                else
                {
                    tx = acc.ConsumeCredits(Math.Abs(diff), $"Ajuste global de créditos do Plano Free ({nextFreeCredits} créditos)");
                }
                await _userRepository.UpdateAsync(acc, ct);
                await _creditRepo.AddAsync(tx, ct);
                updatedAccounts++;
            }
        }

        return Ok(new
        {
            saved = true,
            maxProjectsFree = freeMax,
            maxProjectsPaid = paidMax,
            freePlanInitialCredits = nextFreeCredits,
            updatedAccounts,
            message = request.ApplyToExistingFreeAccounts
                ? $"Limites e Plano Free ({nextFreeCredits} créditos) atualizados! {updatedAccounts} conta(s) Free sincronizada(s)."
                : $"Limites e Plano Free ({nextFreeCredits} créditos) atualizados com sucesso."
        });
    }

    [HttpPut("feature-access")]
    public async Task<IActionResult> UpdateFeatureAccess([FromBody] UpdateFeatureAccessRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var validKeys = FeatureAccessCatalog.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.FeaturePlanAccess ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (request.FeaturePlanAccess is not null)
            {
                foreach (var kv in request.FeaturePlanAccess)
                {
                    var key = kv.Key?.Trim();
                    var val = kv.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(key) &&
                        validKeys.Contains(key) &&
                        (string.Equals(val, "Free", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(val, "Paid", StringComparison.OrdinalIgnoreCase)))
                    {
                        cfg.FeaturePlanAccess[key] = string.Equals(val, "Paid", StringComparison.OrdinalIgnoreCase) ? "Paid" : "Free";
                    }
                }
            }
        }, ct);

        return Ok(new
        {
            saved = true,
            featureAccess = BuildResolvedFeatureAccessMap(_settingsService.GetCurrent().FeaturePlanAccess),
            message = "Permissões Free / Pro atualizadas com sucesso!"
        });
    }

    // ===== CÓDIGOS PROMOCIONAIS PARA INFLUENCIADORES (EXCLUSIVO ADMIN) =====
    [HttpGet("promo-codes")]
    public async Task<IActionResult> ListPromoCodes(CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var list = await _promoService.ListAllAsync(ct);
        return Ok(list);
    }

    [HttpPost("promo-codes")]
    public async Task<IActionResult> CreatePromoCode([FromBody] CreatePromoCodeRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        try
        {
            var created = await _promoService.CreateAsync(
                request.Code,
                request.InfluencerName,
                request.CreditsAmount,
                request.MaxRedemptions,
                request.ExpiresAtUtc,
                ct);
            return Ok(new { created = true, promo = created, message = $"Código '{created.Code}' criado (+{created.CreditsAmount} créditos promocionais)!" });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    [HttpPatch("promo-codes/{id:guid}/toggle")]
    public async Task<IActionResult> TogglePromoCode(Guid id, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var updated = await _promoService.ToggleActiveAsync(id, ct);
        if (updated is null)
            return NotFound(new { message = "Código promocional não encontrado." });

        return Ok(new { updated = true, promo = updated });
    }

    [HttpDelete("promo-codes/{id:guid}")]
    public async Task<IActionResult> DeletePromoCode(Guid id, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var removed = await _promoService.DeleteAsync(id, ct);
        if (!removed)
            return NotFound(new { message = "Código promocional não encontrado." });

        return Ok(new { deleted = true, message = "Código promocional removido com sucesso." });
    }

    [HttpPut("email")]
    public async Task<IActionResult> UpdateEmailSettings([FromBody] UpdateEmailRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        await _settingsService.UpdateAsync(cfg =>
        {
            if (!string.IsNullOrWhiteSpace(request.DeliveryProvider))
            {
                var prov = request.DeliveryProvider.Trim().ToLowerInvariant();
                cfg.Email.DeliveryProvider = prov == "cloudflare" ? "cloudflare" : "smtp";
            }
            cfg.Email.ContactEmail = string.IsNullOrWhiteSpace(request.ContactEmail) ? "hello@myimgtools.net" : request.ContactEmail.Trim();
            if (!string.IsNullOrWhiteSpace(request.WelcomeFromEmail))
                cfg.Email.WelcomeFromEmail = request.WelcomeFromEmail.Trim();
            if (!string.IsNullOrWhiteSpace(request.PromoFromEmail))
                cfg.Email.PromoFromEmail = request.PromoFromEmail.Trim();
            if (!string.IsNullOrWhiteSpace(request.ForwardingDestinationEmail))
                cfg.Email.ForwardingDestinationEmail = request.ForwardingDestinationEmail.Trim();
            cfg.Email.SenderName = string.IsNullOrWhiteSpace(request.SenderName) ? "MyImgTools" : request.SenderName.Trim();
            cfg.Email.AutoSendWelcomeEmail = request.AutoSendWelcomeEmail;
            if (!string.IsNullOrWhiteSpace(request.WelcomeSubjectPtBr)) cfg.Email.WelcomeSubjectPtBr = request.WelcomeSubjectPtBr;
            if (!string.IsNullOrWhiteSpace(request.WelcomeBodyPtBr)) cfg.Email.WelcomeBodyPtBr = request.WelcomeBodyPtBr;
            if (!string.IsNullOrWhiteSpace(request.WelcomeSubjectEnUs)) cfg.Email.WelcomeSubjectEnUs = request.WelcomeSubjectEnUs;
            if (!string.IsNullOrWhiteSpace(request.WelcomeBodyEnUs)) cfg.Email.WelcomeBodyEnUs = request.WelcomeBodyEnUs;
            if (!string.IsNullOrWhiteSpace(request.WelcomeSubjectEs419)) cfg.Email.WelcomeSubjectEs419 = request.WelcomeSubjectEs419;
            if (!string.IsNullOrWhiteSpace(request.WelcomeBodyEs419)) cfg.Email.WelcomeBodyEs419 = request.WelcomeBodyEs419;
            cfg.Email.WelcomeSubject = !string.IsNullOrWhiteSpace(request.WelcomeSubjectEnUs) ? request.WelcomeSubjectEnUs : (request.WelcomeSubject ?? cfg.Email.WelcomeSubject);
            cfg.Email.WelcomeBody = !string.IsNullOrWhiteSpace(request.WelcomeBodyEnUs) ? request.WelcomeBodyEnUs : (request.WelcomeBody ?? cfg.Email.WelcomeBody);

            if (!string.IsNullOrWhiteSpace(request.PromoSubjectPtBr)) cfg.Email.PromoSubjectPtBr = request.PromoSubjectPtBr;
            if (!string.IsNullOrWhiteSpace(request.PromoBodyPtBr)) cfg.Email.PromoBodyPtBr = request.PromoBodyPtBr;
            if (!string.IsNullOrWhiteSpace(request.PromoSubjectEnUs)) cfg.Email.PromoSubjectEnUs = request.PromoSubjectEnUs;
            if (!string.IsNullOrWhiteSpace(request.PromoBodyEnUs)) cfg.Email.PromoBodyEnUs = request.PromoBodyEnUs;
            if (!string.IsNullOrWhiteSpace(request.PromoSubjectEs419)) cfg.Email.PromoSubjectEs419 = request.PromoSubjectEs419;
            if (!string.IsNullOrWhiteSpace(request.PromoBodyEs419)) cfg.Email.PromoBodyEs419 = request.PromoBodyEs419;
            cfg.Email.PromoSubject = !string.IsNullOrWhiteSpace(request.PromoSubjectPtBr) ? request.PromoSubjectPtBr : (request.PromoSubject ?? cfg.Email.PromoSubject);
            cfg.Email.PromoBody = !string.IsNullOrWhiteSpace(request.PromoBodyPtBr) ? request.PromoBodyPtBr : (request.PromoBody ?? cfg.Email.PromoBody);
            cfg.Email.SmtpHost = (request.SmtpHost ?? string.Empty).Trim();
            cfg.Email.SmtpPort = request.SmtpPort > 0 ? request.SmtpPort : 587;
            cfg.Email.SmtpUser = (request.SmtpUser ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(request.SmtpPassword))
                cfg.Email.SmtpPassword = request.SmtpPassword;
            cfg.Email.SmtpUseSsl = request.SmtpUseSsl;
            if (request.CloudflareAccountId is not null)
                cfg.Email.CloudflareAccountId = request.CloudflareAccountId.Trim();
            if (!string.IsNullOrWhiteSpace(request.CloudflareEmailApiToken))
                cfg.Email.CloudflareEmailApiToken = request.CloudflareEmailApiToken.Trim();
        }, ct);

        return Ok(new { saved = true, smtpConfigured = _emailService.IsSmtpConfigured() });
    }

    [HttpPost("email/generate-ai")]
    public async Task<IActionResult> GenerateAiEmail([FromBody] GenerateAiEmailRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var goal = string.IsNullOrWhiteSpace(request.Goal) ? "promo" : request.Goal.Trim().ToLowerInvariant();
        var rawLocale = (request.Locale ?? "all").Trim();
        var isAllLocales = string.Equals(rawLocale, "all", StringComparison.OrdinalIgnoreCase);
        var locale = rawLocale is "pt-BR" or "en-US" or "es-419" ? rawLocale : "en-US";
        var tone = string.IsNullOrWhiteSpace(request.Tone) ? "friendly-professional" : request.Tone.Trim();
        var userPrompt = (request.Prompt ?? string.Empty).Trim();

        var goalDesc = goal switch
        {
            "welcome" => "Welcome email sent immediately after a new user signs up to MyImgTools",
            "update" => "Product update / new features announcement email for MyImgTools users",
            "reactivation" => "Win-back / reactivation email inviting inactive users back to MyImgTools",
            _ => "Promotional campaign / special offer email for MyImgTools users"
        };

        var geminiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
            ?? _configuration["GEMINI_API_KEY"]
            ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(geminiKey))
        {
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(35);

                string systemInstruction;
                string fullPrompt;

                if (isAllLocales)
                {
                    systemInstruction =
                        $"You are a senior multilingual SaaS email copywriter for MyImgTools (https://myimgtools.net), " +
                        $"an all-in-one AI visual studio for E-commerce product packs, YouTube/Reels Thumbnails, Flyers, Social Media videos/audio, and Image Format conversion. " +
                        $"Tone: {tone}. Goal: {goalDesc}. " +
                        $"Generate native, idiomatic versions in ALL THREE languages: Portuguese (Brazil) [pt-BR], English (US) [en-US], and Spanish (Latin America) [es-419]. " +
                        $"Use the exact placeholders {{{{username}}}} and {{{{contactEmail}}}} in every language. " +
                        $"Use https://myimgtools.net/ptbr for pt-BR, https://myimgtools.net/eng for en-US, and https://myimgtools.net/esp for es-419. " +
                        $"Return ONLY a valid JSON object with keys \"pt-BR\", \"en-US\", \"es-419\", where each value is an object with \"subject\" and \"body\" strings (plain text with line breaks, no markdown fences).";

                    fullPrompt = string.IsNullOrWhiteSpace(userPrompt)
                        ? $"Create a high-converting {goalDesc} in pt-BR, en-US, and es-419."
                        : $"Brief / campaign details from the founder:\n{userPrompt}\n\nGenerate the email subject and body in pt-BR, en-US, and es-419.";
                }
                else
                {
                    var langName = locale switch
                    {
                        "pt-BR" => "Portuguese (Brazil)",
                        "es-419" => "Spanish (Latin America)",
                        _ => "English (US)"
                    };
                    var langUrl = locale switch
                    {
                        "pt-BR" => "https://myimgtools.net/ptbr",
                        "es-419" => "https://myimgtools.net/esp",
                        _ => "https://myimgtools.net/eng"
                    };

                    systemInstruction =
                        $"You are a senior SaaS lifecycle & email copywriter for MyImgTools ({langUrl}), " +
                        $"an all-in-one AI visual studio for E-commerce product packs, YouTube/Reels Thumbnails, Flyers, Social Media videos/audio, and Image Format conversion. " +
                        $"Write in {langName}. Tone: {tone}. Goal: {goalDesc}. " +
                        $"Use the exact placeholders {{{{username}}}} for the recipient name and {{{{contactEmail}}}} for the reply/contact email. " +
                        $"Keep the email concise, scannable, persuasive, and free of spammy all-caps. " +
                        $"Return ONLY a valid JSON object with two string keys: \"subject\" and \"body\" (plain text with line breaks, no markdown code fences).";

                    fullPrompt = string.IsNullOrWhiteSpace(userPrompt)
                        ? $"Create a high-converting {goalDesc} in {langName}."
                        : $"Brief / campaign details from the founder:\n{userPrompt}\n\nGenerate the email subject and body in {langName}.";
                }

                var payload = new
                {
                    system_instruction = new { parts = new[] { new { text = systemInstruction } } },
                    contents = new[] { new { role = "user", parts = new[] { new { text = fullPrompt } } } },
                    generationConfig = new
                    {
                        temperature = 0.75,
                        responseMimeType = "application/json"
                    }
                };

                var url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent?key={Uri.EscapeDataString(geminiKey)}";
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };

                using var resp = await client.SendAsync(httpReq, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(raw);
                    var text = doc.RootElement
                        .GetProperty("candidates")[0]
                        .GetProperty("content")
                        .GetProperty("parts")[0]
                        .GetProperty("text")
                        .GetString() ?? string.Empty;

                    var cleaned = text.Trim();
                    if (cleaned.StartsWith("```"))
                    {
                        var firstNl = cleaned.IndexOf('\n');
                        if (firstNl > 0) cleaned = cleaned[(firstNl + 1)..];
                        if (cleaned.EndsWith("```")) cleaned = cleaned[..^3];
                        cleaned = cleaned.Trim();
                    }

                    using var parsed = JsonDocument.Parse(cleaned);
                    if (isAllLocales)
                    {
                        var translations = new Dictionary<string, object>();
                        foreach (var loc in new[] { "pt-BR", "en-US", "es-419" })
                        {
                            if (parsed.RootElement.TryGetProperty(loc, out var locEl) &&
                                locEl.TryGetProperty("subject", out var sp) &&
                                locEl.TryGetProperty("body", out var bp))
                            {
                                var s = sp.GetString()?.Trim();
                                var b = bp.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(s) && !string.IsNullOrWhiteSpace(b))
                                    translations[loc] = new { subject = s, body = b };
                            }
                        }

                        if (translations.Count == 3)
                        {
                            return Ok(new
                            {
                                translations,
                                providerUsed = "Google Gemini 2.5 Flash (3 idiomas)"
                            });
                        }
                    }
                    else
                    {
                        var subj = parsed.RootElement.TryGetProperty("subject", out var sp) ? sp.GetString() : null;
                        var body = parsed.RootElement.TryGetProperty("body", out var bp) ? bp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(subj) && !string.IsNullOrWhiteSpace(body))
                        {
                            return Ok(new
                            {
                                subject = subj.Trim(),
                                body = body.Trim(),
                                providerUsed = "Google Gemini 2.5 Flash"
                            });
                        }
                    }
                }
            }
            catch
            {
                // Cai para template estruturado caso a API externa oscile
            }
        }

        if (isAllLocales)
        {
            var pt = BuildFallbackAiEmail(goal, "pt-BR", userPrompt);
            var en = BuildFallbackAiEmail(goal, "en-US", userPrompt);
            var es = BuildFallbackAiEmail(goal, "es-419", userPrompt);
            return Ok(new
            {
                translations = new Dictionary<string, object>
                {
                    ["pt-BR"] = new { subject = pt.Subject, body = pt.Body },
                    ["en-US"] = new { subject = en.Subject, body = en.Body },
                    ["es-419"] = new { subject = es.Subject, body = es.Body }
                },
                providerUsed = "Template Inteligente Local (3 idiomas)"
            });
        }

        var (fallbackSubject, fallbackBody) = BuildFallbackAiEmail(goal, locale, userPrompt);
        return Ok(new
        {
            subject = fallbackSubject,
            body = fallbackBody,
            providerUsed = "Template Inteligente Local"
        });
    }

    private static (string Subject, string Body) BuildFallbackAiEmail(string goal, string locale, string brief)
    {
        var extra = string.IsNullOrWhiteSpace(brief) ? string.Empty : $"\n\n{brief}";
        if (locale == "pt-BR")
        {
            return goal == "welcome"
                ? (
                    "Bem-vindo(a) ao MyImgTools! 🎨",
                    $"Olá {{{{username}}}},\n\nObrigado por criar sua conta no MyImgTools!\n\nVocê já pode criar imagens para E-commerce, Thumbnails, Flyers, Social Mídia e converter formatos em segundos: https://myimgtools.net{extra}\n\nSe precisar de ajuda, basta responder este e-mail ou escrever para {{{{contactEmail}}}}.\n\nBons projetos,\nEquipe MyImgTools"
                )
                : (
                    "Novidades e Oferta Especial no MyImgTools ✨",
                    $"Olá {{{{username}}}},\n\nTemos novidades incríveis esperando por você no MyImgTools!{extra}\n\nAcesse agora e aproveite os novos recursos: https://myimgtools.net\n\nDúvidas? Fale conosco em {{{{contactEmail}}}}.\n\nAbraços,\nEquipe MyImgTools"
                );
        }
        if (locale == "es-419")
        {
            return goal == "welcome"
                ? (
                    "¡Bienvenido(a) a MyImgTools! 🎨",
                    $"Hola {{{{username}}}},\n\n¡Gracias por unirte a MyImgTools!\n\nYa puedes crear packs de E-commerce, Miniaturas, Flyers y contenido para Redes Sociales en segundos: https://myimgtools.net{extra}\n\n¿Necesitas ayuda? Responde a este correo o escríbenos a {{{{contactEmail}}}}.\n\nSaludos,\nEquipo MyImgTools"
                )
                : (
                    "Novedades y Oferta Especial en MyImgTools ✨",
                    $"Hola {{{{username}}}},\n\n¡Tenemos novedades increíbles para ti en MyImgTools!{extra}\n\nEntra ahora y descúbrelas: https://myimgtools.net\n\nContacto: {{{{contactEmail}}}}.\n\nEquipo MyImgTools"
                );
        }
        return goal == "welcome"
            ? (
                "Welcome to MyImgTools! 🎨",
                $"Hi {{{{username}}}},\n\nThanks for joining MyImgTools! Your creative studio is ready.\n\nCreate E-commerce product packs, YouTube Thumbnails, Flyers, Social Media videos, and convert formats in seconds: https://myimgtools.net{extra}\n\nNeed anything? Just reply to this email or write to {{{{contactEmail}}}}.\n\nHappy creating,\nThe MyImgTools Team"
            )
            : (
                "Special Offer & New Features on MyImgTools ✨",
                $"Hi {{{{username}}}},\n\nWe have exciting news and a special offer waiting for you on MyImgTools!{extra}\n\nExplore what's new now: https://myimgtools.net\n\nQuestions? Reply anytime or contact {{{{contactEmail}}}}.\n\nBest,\nThe MyImgTools Team"
            );
    }

    [HttpPost("email/send-campaign")]
    public async Task<IActionResult> SendCampaign([FromBody] SendCampaignRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var cfg = _settingsService.GetCurrent().Email;
        var promoFrom = string.IsNullOrWhiteSpace(cfg.PromoFromEmail) ? cfg.ContactEmail : cfg.PromoFromEmail;

        (string Subject, string Body, string Locale) ResolvePromoForLocale(string? rawLocale)
        {
            var norm = PortalEmailConfig.NormalizeLocale(rawLocale);
            var (cfgSubj, cfgBody, _) = cfg.GetPromoTemplate(norm);
            return norm switch
            {
                "pt-BR" => (
                    !string.IsNullOrWhiteSpace(request.SubjectPtBr) ? request.SubjectPtBr.Trim() : (!string.IsNullOrWhiteSpace(request.Subject) ? request.Subject.Trim() : cfgSubj),
                    !string.IsNullOrWhiteSpace(request.BodyPtBr) ? request.BodyPtBr : (!string.IsNullOrWhiteSpace(request.Body) ? request.Body : cfgBody),
                    "pt-BR"),
                "es-419" => (
                    !string.IsNullOrWhiteSpace(request.SubjectEs419) ? request.SubjectEs419.Trim() : (!string.IsNullOrWhiteSpace(request.Subject) ? request.Subject.Trim() : cfgSubj),
                    !string.IsNullOrWhiteSpace(request.BodyEs419) ? request.BodyEs419 : (!string.IsNullOrWhiteSpace(request.Body) ? request.Body : cfgBody),
                    "es-419"),
                _ => (
                    !string.IsNullOrWhiteSpace(request.SubjectEnUs) ? request.SubjectEnUs.Trim() : (!string.IsNullOrWhiteSpace(request.Subject) ? request.Subject.Trim() : cfgSubj),
                    !string.IsNullOrWhiteSpace(request.BodyEnUs) ? request.BodyEnUs : (!string.IsNullOrWhiteSpace(request.Body) ? request.Body : cfgBody),
                    "en-US")
            };
        }

        if (!string.IsNullOrWhiteSpace(request.TestEmail))
        {
            var (testSubj, testBodyTpl, testLocale) = ResolvePromoForLocale(request.Locale);
            var body = testBodyTpl
                .Replace("{{username}}", "Alex")
                .Replace("{{contactEmail}}", cfg.ContactEmail);
            var res = await _emailService.SendEmailAsync(request.TestEmail.Trim(), testSubj, body, ct, fromEmailOverride: promoFrom, locale: testLocale);
            return Ok(new
            {
                sentCount = res.Succeeded ? 1 : 0,
                failedCount = res.Succeeded ? 0 : 1,
                smtpConfigured = res.SmtpConfigured,
                message = $"{res.Message} (Idioma do teste: {testLocale})"
            });
        }

        var users = (await _userRepository.GetAllAsync(ct))
            .Where(u => u.IsActive && !string.IsNullOrWhiteSpace(u.Email))
            .ToList();

        int sent = 0, failed = 0, sentPt = 0, sentEn = 0, sentEs = 0;
        string? lastMsg = null;
        foreach (var u in users)
        {
            var (uSubj, uBodyTpl, uLocale) = ResolvePromoForLocale(u.PreferredLocale);
            var body = uBodyTpl
                .Replace("{{username}}", u.Username)
                .Replace("{{contactEmail}}", cfg.ContactEmail);
            var res = await _emailService.SendEmailAsync(u.Email, uSubj, body, ct, fromEmailOverride: promoFrom, locale: uLocale);
            if (res.Succeeded)
            {
                sent++;
                if (uLocale == "pt-BR") sentPt++;
                else if (uLocale == "es-419") sentEs++;
                else sentEn++;
            }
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
            byLocale = new { ptBr = sentPt, enUs = sentEn, es419 = sentEs },
            smtpConfigured = _emailService.IsSmtpConfigured(),
            message = lastMsg ?? $"Campanha multilíngue enviada para {sent} usuário(s) (PT-BR: {sentPt} · EN-US: {sentEn} · ES-419: {sentEs})."
        });
    }

    [HttpPost("test-visitor")]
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

        // Registra o ID na lista de visitantes criados pelo Administrador
        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.TestVisitorIds ??= [];
            if (!cfg.TestVisitorIds.Contains(account.Id))
                cfg.TestVisitorIds.Add(account.Id);
        }, ct);

        EmailSendResult? emailResult = null;
        if (request.SendWelcomeEmail)
        {
            emailResult = await _emailService.SendWelcomeEmailAsync(email, username, normalizedLocale, ct);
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

    [HttpGet("test-visitors")]
    public async Task<IActionResult> ListTestVisitors(CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var trackedIds = new HashSet<Guid>(_settingsService.GetCurrent().TestVisitorIds ?? []);

        // Inclui também visitantes de teste cadastrados anteriormente via Configurações
        var historicalIds = await _db.CreditTransactions
            .AsNoTracking()
            .Where(t => t.Reason.Contains("Visitante de teste cadastrado pelo Admin"))
            .Select(t => t.UserAccountId)
            .Distinct()
            .ToListAsync(ct);

        foreach (var hid in historicalIds)
            trackedIds.Add(hid);

        if (trackedIds.Count == 0)
            return Ok(Array.Empty<object>());

        var visitors = await _db.UserAccounts
            .AsNoTracking()
            .Where(u => trackedIds.Contains(u.Id))
            .OrderByDescending(u => u.CreatedAtUtc)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.Email,
                planTier = u.PlanTier.ToString(),
                u.CreditBalance,
                u.PreferredLocale,
                u.IsActive,
                u.CreatedAtUtc
            })
            .ToListAsync(ct);

        return Ok(visitors);
    }

    [HttpPut("test-visitors/{id:guid}")]
    public async Task<IActionResult> UpdateTestVisitor(Guid id, [FromBody] UpdateTestVisitorRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var user = await _userRepository.GetByIdAsync(id, ct);
        if (user is null)
            return NotFound(new { message = "Visitante não encontrado." });

        if (IsEnvAdminMatch(user.Email, user.Username, user.GoogleEmail, user.FacebookEmail))
            return Conflict(new { message = "Não é permitido alterar uma conta oficial de Administrador por este endpoint." });

        var nextUsername = string.IsNullOrWhiteSpace(request.Username) ? user.Username : request.Username.Trim();
        var nextEmail = string.IsNullOrWhiteSpace(request.Email) ? user.Email : request.Email.Trim().ToLowerInvariant();

        if (nextUsername.Length < 3)
            return BadRequest(new { message = "Nome de usuário deve ter pelo menos 3 caracteres." });
        if (!nextEmail.Contains('@'))
            return BadRequest(new { message = "Informe um e-mail válido." });

        if (!string.Equals(nextUsername, user.Username, StringComparison.OrdinalIgnoreCase))
        {
            var existingByName = await _userRepository.GetByUsernameAsync(nextUsername, ct);
            if (existingByName is not null && existingByName.Id != user.Id)
                return Conflict(new { message = $"Usuário '{nextUsername}' já está em uso." });
        }

        if (!string.Equals(nextEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            var existingByEmail = await _userRepository.GetByEmailAsync(nextEmail, ct);
            if (existingByEmail is not null && existingByEmail.Id != user.Id)
                return Conflict(new { message = $"E-mail '{nextEmail}' já está em uso." });
        }

        user.UpdateIdentity(nextUsername, nextEmail);

        if (!string.IsNullOrWhiteSpace(request.PlanTier))
        {
            var plan = string.Equals(request.PlanTier, "Paid", StringComparison.OrdinalIgnoreCase)
                ? UserPlanTier.Paid
                : UserPlanTier.Free;
            user.UpdatePlanTier(plan);
        }

        if (!string.IsNullOrWhiteSpace(request.PreferredLocale) &&
            request.PreferredLocale is "pt-BR" or "en-US" or "es-419")
        {
            user.UpdatePreferences(user.PreferredTheme, request.PreferredLocale);
        }

        if (request.IsActive.HasValue)
            user.SetActive(request.IsActive.Value);

        if (!string.IsNullOrWhiteSpace(request.NewPassword))
        {
            if (request.NewPassword.Trim().Length < 6)
                return BadRequest(new { message = "A nova senha deve ter pelo menos 6 caracteres." });
            user.UpdatePasswordHash(PasswordHasher.Hash(request.NewPassword.Trim()));
        }

        await _userRepository.UpdateAsync(user, ct);

        return Ok(new
        {
            updated = true,
            id = user.Id,
            username = user.Username,
            email = user.Email,
            planTier = user.PlanTier.ToString(),
            creditBalance = user.CreditBalance,
            preferredLocale = user.PreferredLocale,
            isActive = user.IsActive,
            message = $"Perfil de '{user.Username}' atualizado com sucesso!"
        });
    }

    [HttpPost("test-visitors/{id:guid}/credits")]
    public async Task<IActionResult> AddTestVisitorCredits(Guid id, [FromBody] AddVisitorCreditsRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        if (request.Amount <= 0 || request.Amount > 100000)
            return BadRequest(new { message = "Informe uma quantidade de créditos entre 1 e 100.000." });

        var user = await _userRepository.GetByIdAsync(id, ct);
        if (user is null)
            return NotFound(new { message = "Visitante não encontrado." });

        var reason = string.IsNullOrWhiteSpace(request.Reason)
            ? "Créditos adicionados pelo Administrador (Visitante Teste)"
            : request.Reason.Trim();

        var tx = user.AddCredits(request.Amount, CreditTransactionType.AdminAdjustment, reason);
        await _userRepository.UpdateAsync(user, ct);
        await _creditRepo.AddAsync(tx, ct);

        return Ok(new
        {
            added = true,
            id = user.Id,
            username = user.Username,
            addedAmount = request.Amount,
            creditBalance = user.CreditBalance,
            message = $"+{request.Amount} créditos adicionados para '{user.Username}' (novo saldo: {user.CreditBalance})."
        });
    }

    [HttpDelete("test-visitors/{id:guid}")]
    public async Task<IActionResult> DeleteTestVisitor(Guid id, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var user = await _userRepository.GetByIdAsync(id, ct);
        if (user is null)
            return NotFound(new { message = "Visitante não encontrado." });

        if (IsEnvAdminMatch(user.Email, user.Username, user.GoogleEmail, user.FacebookEmail))
            return Conflict(new { message = "Não é permitido excluir uma conta oficial de Administrador." });

        await using var dbTx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            await _db.UserLibraryItems.Where(x => x.UserAccountId == id).ExecuteDeleteAsync(ct);
            await _db.CreditTransactions.Where(x => x.UserAccountId == id).ExecuteDeleteAsync(ct);
            await _db.PlatformPresets.Where(x => x.OwnerId == id && !x.IsSystemDefault).ExecuteDeleteAsync(ct);

            var jobIds = await _db.ImageProcessingJobs
                .Where(x => x.OwnerId == id)
                .Select(x => x.Id)
                .ToListAsync(ct);
            if (jobIds.Count > 0)
            {
                await _db.ProcessedImages.Where(x => jobIds.Contains(x.ProcessingJobId)).ExecuteDeleteAsync(ct);
                await _db.ImageProcessingJobs.Where(x => x.OwnerId == id).ExecuteDeleteAsync(ct);
            }

            await _db.MediaAssets.Where(x => x.OwnerId == id).ExecuteDeleteAsync(ct);
            await _db.UserAccounts.Where(x => x.Id == id).ExecuteDeleteAsync(ct);

            await dbTx.CommitAsync(ct);
        }
        catch
        {
            await dbTx.RollbackAsync(ct);
            throw;
        }

        await _settingsService.UpdateAsync(cfg =>
        {
            cfg.TestVisitorIds?.RemoveAll(x => x == id);
        }, ct);

        return Ok(new
        {
            deleted = true,
            id,
            username = user.Username,
            message = $"Conta de teste '{user.Username}' excluída permanentemente."
        });
    }

    [HttpGet("overview")]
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

    private string GetPresetsCatalogBaseUrl()
    {
        var baseUrl = _configuration["PresetsCatalogApi:BaseUrl"]
            ?? _configuration["Gateway:PresetsCatalogBaseUrl"]
            ?? "http://localhost:8081";
        return baseUrl.TrimEnd('/');
    }

    private string? MintInternalCatalogToken()
    {
        var svcClient = _oauthOptions.Clients.FirstOrDefault(c =>
            c.AllowedGrantTypes.Any(g => string.Equals(g, "client_credentials", StringComparison.OrdinalIgnoreCase)) &&
            c.AllowedScopes.Any(s => string.Equals(s, OAuth2Scopes.PresetsWrite, StringComparison.OrdinalIgnoreCase)));

        if (svcClient is not null)
        {
            var tokenRes = _tokenService.IssueToken(new OAuthTokenRequest(
                GrantType: "client_credentials",
                ClientId: svcClient.ClientId,
                ClientSecret: svcClient.ClientSecret,
                Scope: $"{OAuth2Scopes.PresetsRead} {OAuth2Scopes.PresetsWrite}"));
            if (tokenRes.Succeeded && !string.IsNullOrWhiteSpace(tokenRes.Token?.AccessToken))
                return tokenRes.Token.AccessToken;
        }

        var authHeader = Request.Headers.Authorization.ToString();
        return authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader["Bearer ".Length..].Trim()
            : null;
    }

    [HttpGet("ecommerce")]
    public async Task<IActionResult> GetEcommerceManagement(CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var dbPresets = await _db.PlatformPresets.AsNoTracking().ToListAsync(ct);
        var dbByPortal = dbPresets
            .GroupBy(p => p.PortalName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => new
                {
                    PortalName = g.First().PortalName,
                    Platform = g.First().Platform.ToString(),
                    Count = g.Count(),
                    ImageTypes = g.Select(x => x.ImageType.ToString()).Distinct().OrderBy(x => x).ToArray()
                },
                StringComparer.OrdinalIgnoreCase);

        JsonElement? statusJson = null;
        var collectorPortals = new List<(Guid Id, string Name, string Platform, string? ReferenceUrl, string? Notes, bool Enabled, DateTime? LastAnalyzedAtUtc)>();
        bool collectorReachable = false;
        string? collectorWarning = null;

        try
        {
            var client = _httpClientFactory.CreateClient();
            var catalogBase = GetPresetsCatalogBaseUrl();
            var token = MintInternalCatalogToken();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{catalogBase}/api/v1/ai/status");
            using var portalsReq = new HttpRequestMessage(HttpMethod.Get, $"{catalogBase}/api/v1/portals");
            if (!string.IsNullOrWhiteSpace(token))
            {
                statusReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                portalsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            var statusTask = client.SendAsync(statusReq, cts.Token);
            var portalsTask = client.SendAsync(portalsReq, cts.Token);
            await Task.WhenAll(statusTask, portalsTask);

            using var statusResp = statusTask.Result;
            using var portalsResp = portalsTask.Result;

            if (statusResp.IsSuccessStatusCode)
            {
                collectorReachable = true;
                var raw = await statusResp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(raw);
                statusJson = doc.RootElement.Clone();
            }
            else
            {
                collectorWarning = $"PresetsCatalogApi status retornou HTTP {(int)statusResp.StatusCode}.";
            }

            if (portalsResp.IsSuccessStatusCode)
            {
                var rawP = await portalsResp.Content.ReadAsStringAsync(cts.Token);
                using var docP = JsonDocument.Parse(rawP);
                if (docP.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in docP.RootElement.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var g) ? g : Guid.Empty;
                        var name = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                        var plat = el.TryGetProperty("platform", out var plEl) ? (plEl.GetString() ?? "Custom") : "Custom";
                        var refUrl = el.TryGetProperty("referenceUrl", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
                        var notes = el.TryGetProperty("notes", out var ntEl) && ntEl.ValueKind == JsonValueKind.String ? ntEl.GetString() : null;
                        var enabled = !el.TryGetProperty("enabled", out var enEl) || enEl.ValueKind != JsonValueKind.False;
                        DateTime? lastAt = el.TryGetProperty("lastAnalyzedAtUtc", out var laEl) && laEl.ValueKind == JsonValueKind.String && DateTime.TryParse(laEl.GetString(), out var dt)
                            ? dt.ToUniversalTime()
                            : null;
                        if (!string.IsNullOrWhiteSpace(name))
                            collectorPortals.Add((id, name, plat, refUrl, notes, enabled, lastAt));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            collectorWarning = $"Coletor PresetsCatalogApi indisponível no momento: {ex.Message}";
        }

        // Mescla portais do coletor + portais já existentes no PostgreSQL
        var merged = new List<object>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cp in collectorPortals)
        {
            seenNames.Add(cp.Name);
            dbByPortal.TryGetValue(cp.Name, out var dbInfo);
            merged.Add(new
            {
                portalId = cp.Id == Guid.Empty ? (Guid?)null : cp.Id,
                portalName = cp.Name,
                platform = cp.Platform,
                referenceUrl = cp.ReferenceUrl,
                notes = cp.Notes,
                enabled = cp.Enabled,
                inCollector = true,
                presetsCount = dbInfo?.Count ?? 0,
                imageTypes = dbInfo?.ImageTypes ?? Array.Empty<string>(),
                lastAnalyzedAtUtc = cp.LastAnalyzedAtUtc
            });
        }

        foreach (var kv in dbByPortal.OrderBy(x => x.Value.PortalName))
        {
            if (seenNames.Contains(kv.Key)) continue;
            merged.Add(new
            {
                portalId = (Guid?)null,
                portalName = kv.Value.PortalName,
                platform = kv.Value.Platform,
                referenceUrl = (string?)null,
                notes = "Presente no banco de dados",
                enabled = true,
                inCollector = false,
                presetsCount = kv.Value.Count,
                imageTypes = kv.Value.ImageTypes,
                lastAnalyzedAtUtc = (DateTime?)null
            });
        }

        return Ok(new
        {
            collectorReachable,
            collectorWarning,
            collectorStatus = statusJson,
            serverUtc = DateTime.UtcNow,
            totalPresetsInDb = dbPresets.Count,
            ecommerces = merged,
            availablePlatforms = Enum.GetNames<EcommercePlatform>()
        });
    }

    [HttpPost("ecommerce")]
    public async Task<IActionResult> AddEcommercePortal([FromBody] AddEcommercePortalRequest request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length < 2 || name.Length > 80)
            return BadRequest(new { message = "Informe um nome de e-commerce válido (entre 2 e 80 caracteres)." });

        if (!Enum.TryParse<EcommercePlatform>(request.Platform, ignoreCase: true, out var platform))
            platform = EcommercePlatform.Custom;

        var referenceUrl = string.IsNullOrWhiteSpace(request.ReferenceUrl) ? null : request.ReferenceUrl.Trim();
        if (referenceUrl is not null && !Uri.TryCreate(referenceUrl, UriKind.Absolute, out _))
            return BadRequest(new { message = "A URL de referência deve ser uma URL válida (ex: https://...)." });

        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();

        // 1. Registra no PresetsCatalogApi para entrar na coleta automática e manual
        Guid? collectorPortalId = null;
        string? collectorNote = null;
        try
        {
            var client = _httpClientFactory.CreateClient();
            var catalogBase = GetPresetsCatalogBaseUrl();
            var token = MintInternalCatalogToken();
            var payload = JsonSerializer.Serialize(new
            {
                name,
                platform = platform.ToString(),
                referenceUrl,
                notes
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{catalogBase}/api/v1/portals")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await client.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var raw = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var g))
                    collectorPortalId = g;
            }
            else
            {
                collectorNote = $"Aviso ao registrar no coletor: HTTP {(int)resp.StatusCode}.";
            }
        }
        catch (Exception ex)
        {
            collectorNote = $"Aviso ao registrar no coletor: {ex.Message}";
        }

        // 2. Cria presets iniciais no PostgreSQL para aparecer imediatamente na aba E-commerce (com suporte às 3 variações de Banner & Vertical)
        int createdPresetsCount = 0;
        if (request.CreateStarterPresets)
        {
            var alreadyExists = await _db.PlatformPresets
                .AsNoTracking()
                .AnyAsync(p => p.PortalName.ToLower() == name.ToLower(), ct);

            if (!alreadyExists)
            {
                var starterPresets = new[]
                {
                    new PlatformPreset(
                        name: $"{name} - Foto Principal (1:1)",
                        platform: platform,
                        targetDimensions: new Dimensions(1200, 1200),
                        outputFormat: ImageFormat.Jpeg,
                        quality: 92,
                        backgroundColorHex: "#FFFFFF",
                        isSystemDefault: true,
                        imageType: PresetImageType.ProductMain,
                        portalName: name,
                        portalUrl: referenceUrl,
                        formattingDescription: "Foto principal quadrada HD com enquadramento comercial."),
                    new PlatformPreset(
                        name: $"{name} - Galeria de Produto",
                        platform: platform,
                        targetDimensions: new Dimensions(1200, 1200),
                        outputFormat: ImageFormat.WebP,
                        quality: 90,
                        backgroundColorHex: "#FFFFFF",
                        isSystemDefault: true,
                        imageType: PresetImageType.ProductGallery,
                        portalName: name,
                        portalUrl: referenceUrl,
                        formattingDescription: "Imagem secundária de galeria otimizada para carregamento rápido."),
                    new PlatformPreset(
                        name: $"{name} - Banner da Loja",
                        platform: platform,
                        targetDimensions: new Dimensions(1920, 600),
                        outputFormat: ImageFormat.WebP,
                        quality: 90,
                        isSystemDefault: true,
                        imageType: PresetImageType.StoreBanner,
                        portalName: name,
                        portalUrl: referenceUrl,
                        formattingDescription: "Banner horizontal (gera automaticamente 3 variações: Esquerda, Centro e Direita)."),
                    new PlatformPreset(
                        name: $"{name} - Capa Vertical / Vídeo",
                        platform: platform,
                        targetDimensions: new Dimensions(1080, 1920),
                        outputFormat: ImageFormat.WebP,
                        quality: 90,
                        isSystemDefault: true,
                        imageType: PresetImageType.VideoCover,
                        portalName: name,
                        portalUrl: referenceUrl,
                        formattingDescription: "Capa vertical 9:16 (gera automaticamente 3 variações: Topo, Meio e Baixo).")
                };

                _db.PlatformPresets.AddRange(starterPresets);
                await _db.SaveChangesAsync(ct);
                createdPresetsCount = starterPresets.Length;
            }
        }

        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", ct);

        return Ok(new
        {
            added = true,
            portalId = collectorPortalId,
            portalName = name,
            platform = platform.ToString(),
            createdPresetsCount,
            collectorNote,
            message = $"E-commerce '{name}' adicionado com sucesso!"
        });
    }

    [HttpDelete("ecommerce")]
    public async Task<IActionResult> RemoveEcommercePortal(
        [FromQuery] string portalName,
        [FromQuery] Guid? portalId = null,
        CancellationToken ct = default)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        var normalized = (portalName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
            return BadRequest(new { message = "Informe o nome do e-commerce a remover." });

        // 1. Remove todos os presets deste portal no PostgreSQL
        var presetsToDelete = await _db.PlatformPresets
            .Where(p => p.PortalName.ToLower() == normalized.ToLower())
            .ToListAsync(ct);

        if (presetsToDelete.Count > 0)
        {
            _db.PlatformPresets.RemoveRange(presetsToDelete);
            await _db.SaveChangesAsync(ct);
        }

        // 2. Remove do registro da PresetsCatalogApi para não ser recriado na próxima coleta automática
        bool removedFromCollector = false;
        try
        {
            var client = _httpClientFactory.CreateClient();
            var catalogBase = GetPresetsCatalogBaseUrl();
            var token = MintInternalCatalogToken();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            if (portalId.HasValue && portalId.Value != Guid.Empty)
            {
                using var delIdReq = new HttpRequestMessage(HttpMethod.Delete, $"{catalogBase}/api/v1/portals/{portalId.Value}");
                if (!string.IsNullOrWhiteSpace(token))
                    delIdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var respId = await client.SendAsync(delIdReq, cts.Token);
                if (respId.IsSuccessStatusCode) removedFromCollector = true;
            }

            using var delNameReq = new HttpRequestMessage(HttpMethod.Delete, $"{catalogBase}/api/v1/portals/by-name/{Uri.EscapeDataString(normalized)}");
            if (!string.IsNullOrWhiteSpace(token))
                delNameReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var respName = await client.SendAsync(delNameReq, cts.Token);
            if (respName.IsSuccessStatusCode) removedFromCollector = true;
        }
        catch
        {
            // Mantém remoção no banco mesmo se o coletor estiver reiniciando
        }

        if (_cache is not null)
            await _cache.RemoveByPrefixAsync("presets:", ct);

        return Ok(new
        {
            removed = true,
            portalName = normalized,
            removedPresetsCount = presetsToDelete.Count,
            removedFromCollector,
            message = $"E-commerce '{normalized}' removido ({presetsToDelete.Count} formato(s) excluído(s))."
        });
    }

    [HttpPost("ecommerce/run-collector")]
    public async Task<IActionResult> RunEcommerceCollector([FromBody] RunEcommerceCollectorRequest? request, CancellationToken ct)
    {
        if (!await IsAdminAuthorizedAsync(ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Acesso restrito ao Administrador." });

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(3);
            var catalogBase = GetPresetsCatalogBaseUrl();
            var token = MintInternalCatalogToken();

            var payload = JsonSerializer.Serialize(new
            {
                portalId = request?.PortalId,
                autoPublish = true
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{catalogBase}/api/v1/ai/analyze")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await client.SendAsync(req, ct);
            var rawBody = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                return StatusCode((int)resp.StatusCode, new
                {
                    message = $"Falha ao executar coleta de e-commerces (HTTP {(int)resp.StatusCode})."
                });
            }

            if (_cache is not null)
                await _cache.RemoveByPrefixAsync("presets:", ct);

            using var doc = JsonDocument.Parse(rawBody);
            return Ok(new
            {
                succeeded = true,
                executedAtUtc = DateTime.UtcNow,
                report = doc.RootElement.Clone(),
                message = "Coleta de dados dos e-commerces executada com sucesso!"
            });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                message = $"Não foi possível executar o coletor de e-commerces: {ex.Message}"
            });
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
