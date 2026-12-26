using System.Text.Json;
using Aplication.Billing;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Services;

public sealed class PortalEmailConfig
{
    public string DeliveryProvider { get; set; } = "cloudflare"; // "cloudflare" | "smtp"
    public string ContactEmail { get; set; } = "hello@myimgtools.net";
    public string WelcomeFromEmail { get; set; } = "welcome@myimgtools.net";
    public string PromoFromEmail { get; set; } = "promo@myimgtools.net";
    public string ForwardingDestinationEmail { get; set; } = "rodrigomyimgtools@outlook.com";
    public string SenderName { get; set; } = "MyImgTools";
    public bool AutoSendWelcomeEmail { get; set; } = true;

    // Legado / fallback padrão (EN-US)
    public string WelcomeSubject { get; set; } = "Welcome to MyImgTools! Your creative studio is ready";
    public string WelcomeBody { get; set; } =
        "Hi {{username}},\n\nWelcome to MyImgTools! Thank you for joining us. Your account is active with your starter credits to create e-commerce product packs, layered flyers, thumbnails, and AI studio assets.\n\nStart creating now: https://myimgtools.net/eng\n\nIf you ever need anything, just reply to {{contactEmail}}.\nMyImgTools Team";

    // Templates de Boas-Vindas por idioma
    public string WelcomeSubjectPtBr { get; set; } = "Bem-vindo(a) ao MyImgTools! Seu estúdio criativo está pronto";
    public string WelcomeBodyPtBr { get; set; } =
        "Olá {{username}},\n\nObrigado por criar sua conta no MyImgTools! Sua conta já está ativa com seus créditos iniciais para criar pacotes de E-commerce, Thumbnails, Flyers em camadas, Social Mídia e conversões de formato.\n\nComece a criar agora: https://myimgtools.net/ptbr\n\nSe precisar de qualquer ajuda, basta responder este e-mail ou escrever para {{contactEmail}}.\nEquipe MyImgTools";

    public string WelcomeSubjectEnUs { get; set; } = "Welcome to MyImgTools! Your creative studio is ready";
    public string WelcomeBodyEnUs { get; set; } =
        "Hi {{username}},\n\nWelcome to MyImgTools! Thank you for joining us. Your account is active with your starter credits to create e-commerce product packs, YouTube thumbnails, layered flyers, social media videos, and format conversions.\n\nStart creating now: https://myimgtools.net/eng\n\nIf you ever need anything, just reply to {{contactEmail}}.\nMyImgTools Team";

    public string WelcomeSubjectEs419 { get; set; } = "¡Bienvenido(a) a MyImgTools! Tu estudio creativo está listo";
    public string WelcomeBodyEs419 { get; set; } =
        "Hola {{username}},\n\n¡Gracias por unirte a MyImgTools! Tu cuenta ya está activa con tus créditos iniciales para crear packs de E-commerce, miniaturas, flyers en capas, contenido para redes sociales y conversiones de formato.\n\nEmpieza a crear ahora: https://myimgtools.net/esp\n\nSi necesitas ayuda, responde a este correo o escríbenos a {{contactEmail}}.\nEquipo MyImgTools";

    // Legado / fallback padrão (PT-BR)
    public string PromoSubject { get; set; } = "Novidades e Promoções Especiais no MyImgTools";
    public string PromoBody { get; set; } =
        "Olá {{username}},\n\nTemos novidades incríveis e recursos recém-lançados no MyImgTools! Confira os novos editores em camadas, pacotes de e-commerce com 3 variações e pacotes promocionais de créditos.\n\nAcesse: https://myimgtools.net/ptbr\n\nEquipe MyImgTools";

    // Templates de Promoções por idioma
    public string PromoSubjectPtBr { get; set; } = "Novidades e Promoções Especiais no MyImgTools";
    public string PromoBodyPtBr { get; set; } =
        "Olá {{username}},\n\nTemos novidades incríveis e recursos recém-lançados no MyImgTools! Confira os novos editores em camadas, pacotes de e-commerce com 3 variações e pacotes promocionais de créditos.\n\nAcesse: https://myimgtools.net/ptbr\n\nDúvidas? Fale conosco em {{contactEmail}}.\nEquipe MyImgTools";

    public string PromoSubjectEnUs { get; set; } = "New Features & Special Offer on MyImgTools";
    public string PromoBodyEnUs { get; set; } =
        "Hi {{username}},\n\nWe have exciting updates and special offers waiting for you on MyImgTools! Explore our layered editors, 3-variation e-commerce packs, and promotional credit bundles.\n\nCheck it out: https://myimgtools.net/eng\n\nQuestions? Reach us at {{contactEmail}}.\nMyImgTools Team";

    public string PromoSubjectEs419 { get; set; } = "Novedades y Oferta Especial en MyImgTools";
    public string PromoBodyEs419 { get; set; } =
        "Hola {{username}},\n\n¡Tenemos novedades increíbles y ofertas especiales esperándote en MyImgTools! Descubre nuestros editores en capas, packs de e-commerce con 3 variaciones y paquetes promocionales de créditos.\n\nExplora ahora: https://myimgtools.net/esp\n\n¿Dudas? Escríbenos a {{contactEmail}}.\nEquipo MyImgTools";

    public string SmtpHost { get; set; } = "smtp-mail.outlook.com";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = "rodrigomyimgtools@outlook.com";
    public string SmtpPassword { get; set; } = string.Empty;
    public bool SmtpUseSsl { get; set; } = true;
    public string CloudflareAccountId { get; set; } = "7506213f3a93cadd1a42b4aea0d5026b";
    public string CloudflareEmailApiToken { get; set; } = string.Empty;

    public static string NormalizeLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return "en-US";
        var l = locale.Trim().ToLowerInvariant();
        if (l.StartsWith("pt")) return "pt-BR";
        if (l.StartsWith("es")) return "es-419";
        return "en-US";
    }

    public (string Subject, string Body, string Locale) GetWelcomeTemplate(string? locale)
    {
        var norm = NormalizeLocale(locale);
        return norm switch
        {
            "pt-BR" => (
                string.IsNullOrWhiteSpace(WelcomeSubjectPtBr) ? WelcomeSubject : WelcomeSubjectPtBr,
                string.IsNullOrWhiteSpace(WelcomeBodyPtBr) ? WelcomeBody : WelcomeBodyPtBr,
                "pt-BR"),
            "es-419" => (
                string.IsNullOrWhiteSpace(WelcomeSubjectEs419) ? WelcomeSubject : WelcomeSubjectEs419,
                string.IsNullOrWhiteSpace(WelcomeBodyEs419) ? WelcomeBody : WelcomeBodyEs419,
                "es-419"),
            _ => (
                string.IsNullOrWhiteSpace(WelcomeSubjectEnUs) ? WelcomeSubject : WelcomeSubjectEnUs,
                string.IsNullOrWhiteSpace(WelcomeBodyEnUs) ? WelcomeBody : WelcomeBodyEnUs,
                "en-US")
        };
    }

    public (string Subject, string Body, string Locale) GetPromoTemplate(string? locale)
    {
        var norm = NormalizeLocale(locale);
        return norm switch
        {
            "pt-BR" => (
                string.IsNullOrWhiteSpace(PromoSubjectPtBr) ? PromoSubject : PromoSubjectPtBr,
                string.IsNullOrWhiteSpace(PromoBodyPtBr) ? PromoBody : PromoBodyPtBr,
                "pt-BR"),
            "es-419" => (
                string.IsNullOrWhiteSpace(PromoSubjectEs419) ? PromoSubject : PromoSubjectEs419,
                string.IsNullOrWhiteSpace(PromoBodyEs419) ? PromoBody : PromoBodyEs419,
                "es-419"),
            _ => (
                string.IsNullOrWhiteSpace(PromoSubjectEnUs) ? PromoSubject : PromoSubjectEnUs,
                string.IsNullOrWhiteSpace(PromoBodyEnUs) ? PromoBody : PromoBodyEnUs,
                "en-US")
        };
    }
}

public sealed class PortalAdminConfig
{
    public Dictionary<string, string> AiAssignments { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image_generation"] = "google-gemini-image",
        ["background_removal"] = "isnet-local",
        ["contextual_scene"] = "google-gemini-image",
        ["ecommerce_product_shot"] = "local-ecommerce-engine",
        ["flyer_planning"] = "google-gemini-2.5-flash",
        ["audio_tts"] = "elevenlabs-multilingual-v2",
        ["video_generation"] = "fal-kling-video",
        ["elements_gallery"] = "pixabay-transparent"
    };

    public Dictionary<string, int> ServiceCostOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, BillingCatalog.OfferPriceOverride> OfferOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int MaxProjectsFree { get; set; } = 3;
    public int MaxProjectsPaid { get; set; } = 30;
    public int FreePlanInitialCredits { get; set; } = 10;

    public List<Guid> TestVisitorIds { get; set; } = [];

    public Dictionary<string, string> FeaturePlanAccess { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PortalEmailConfig Email { get; set; } = new();
}

public interface IPortalAdminSettingsService
{
    PortalAdminConfig GetCurrent();
    Task LoadFromDatabaseAsync(CancellationToken ct = default);
    Task<PortalAdminConfig> UpdateAsync(Action<PortalAdminConfig> mutator, CancellationToken ct = default);
}

public sealed class PortalAdminSettingsService : IPortalAdminSettingsService
{
    private const string SettingsKey = "portal_admin_config_v1";
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private PortalAdminConfig _current = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public PortalAdminSettingsService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public PortalAdminConfig GetCurrent() => _current;

    public async Task LoadFromDatabaseAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(ct);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """SELECT "JsonValue" FROM "PortalSettings" WHERE "Key" = @k LIMIT 1;""";
            var p = cmd.CreateParameter();
            p.ParameterName = "@k";
            p.Value = SettingsKey;
            cmd.Parameters.Add(p);

            var raw = await cmd.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parsed = JsonSerializer.Deserialize<PortalAdminConfig>(raw, JsonOpts);
                if (parsed is not null)
                {
                    _current = parsed;
                }
            }

            ApplyToCatalog(_current);
        }
        catch
        {
            // Mantém defaults se a tabela ainda não existir
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<PortalAdminConfig> UpdateAsync(Action<PortalAdminConfig> mutator, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            mutator(_current);
            ApplyToCatalog(_current);

            var json = JsonSerializer.Serialize(_current, JsonOpts);
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(ct);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO "PortalSettings" ("Key", "JsonValue", "UpdatedAtUtc")
                VALUES (@k, @v, @u)
                ON CONFLICT ("Key") DO UPDATE SET "JsonValue" = EXCLUDED."JsonValue", "UpdatedAtUtc" = EXCLUDED."UpdatedAtUtc";
                """;

            var pk = cmd.CreateParameter(); pk.ParameterName = "@k"; pk.Value = SettingsKey; cmd.Parameters.Add(pk);
            var pv = cmd.CreateParameter(); pv.ParameterName = "@v"; pv.Value = json; cmd.Parameters.Add(pv);
            var pu = cmd.CreateParameter(); pu.ParameterName = "@u"; pu.Value = DateTime.UtcNow; cmd.Parameters.Add(pu);

            await cmd.ExecuteNonQueryAsync(ct);
            return _current;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static void ApplyToCatalog(PortalAdminConfig cfg)
    {
        BillingCatalog.ApplyDynamicOverrides(cfg.ServiceCostOverrides, cfg.OfferOverrides);
    }
}
