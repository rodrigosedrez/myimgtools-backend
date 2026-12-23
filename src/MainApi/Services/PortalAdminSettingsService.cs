using System.Text.Json;
using Aplication.Billing;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Services;

public sealed class PortalEmailConfig
{
    public string ContactEmail { get; set; } = "contact@myimgtools.net";
    public string SenderName { get; set; } = "MyImgTools";
    public bool AutoSendWelcomeEmail { get; set; } = true;
    public string WelcomeSubject { get; set; } = "Bem-vindo ao MyImgTools! Obrigado pelo seu cadastro";
    public string WelcomeBody { get; set; } =
        "Olá {{username}},\n\nMuito obrigado por se cadastrar no MyImgTools! Sua conta já está ativa com seus créditos iniciais para criar flyers, thumbnails, fotos de e-commerce e conteúdos com IA.\n\nAcesse agora: https://myimgtools.net\n\nQualquer dúvida, responda para {{contactEmail}}.\nEquipe MyImgTools";
    public string PromoSubject { get; set; } = "Novidades e Promoções Especiais no MyImgTools";
    public string PromoBody { get; set; } =
        "Olá {{username}},\n\nTemos novidades incríveis e recursos recém-lançados no MyImgTools! Confira os novos editores em camadas, molduras com recorte automático e pacotes promocionais de créditos.\n\nAcesse: https://myimgtools.net\n\nEquipe MyImgTools";
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = string.Empty;
    public string SmtpPassword { get; set; } = string.Empty;
    public bool SmtpUseSsl { get; set; } = true;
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
