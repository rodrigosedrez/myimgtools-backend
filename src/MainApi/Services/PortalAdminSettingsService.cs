using System.Text.Json;
using Aplication.Billing;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Services;

public sealed class PortalEmailConfig
{
    public string DeliveryProvider { get; set; } = "smtp"; // "smtp" | "cloudflare"
    public string ContactEmail { get; set; } = "hello@myimgtools.net";
    public string WelcomeFromEmail { get; set; } = "welcome@myimgtools.net";
    public string PromoFromEmail { get; set; } = "promo@myimgtools.net";
    public string ForwardingDestinationEmail { get; set; } = "rodrigomyimgtools@outlook.com";
    public string SenderName { get; set; } = "MyImgTools";
    public bool AutoSendWelcomeEmail { get; set; } = true;
    public string WelcomeSubject { get; set; } = "Welcome to MyImgTools! Your creative studio is ready";
    public string WelcomeBody { get; set; } =
        "Hi {{username}},\n\nWelcome to MyImgTools! Thank you for joining us. Your account is active with your starter credits to create e-commerce product packs, layered flyers, thumbnails, and AI studio assets.\n\nStart creating now: https://myimgtools.net\n\nIf you ever need anything, just reply to {{contactEmail}}.\nMyImgTools Team";
    public string PromoSubject { get; set; } = "Novidades e Promoções Especiais no MyImgTools";
    public string PromoBody { get; set; } =
        "Olá {{username}},\n\nTemos novidades incríveis e recursos recém-lançados no MyImgTools! Confira os novos editores em camadas, pacotes de e-commerce com 3 variações e pacotes promocionais de créditos.\n\nAcesse: https://myimgtools.net\n\nEquipe MyImgTools";
    public string SmtpHost { get; set; } = "smtp-mail.outlook.com";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = "rodrigomyimgtools@outlook.com";
    public string SmtpPassword { get; set; } = string.Empty;
    public bool SmtpUseSsl { get; set; } = true;
    public string CloudflareAccountId { get; set; } = string.Empty;
    public string CloudflareEmailApiToken { get; set; } = string.Empty;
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
