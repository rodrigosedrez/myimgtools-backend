using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Aplication.Billing;
using Aplication.Caching;
using Aplication.Storage;
using CrossCutting.IoC;
using Domain.Entities;
using Domain.Repositories;
using Infrastructure.Context;
using MainApi.Messaging;
using MainApi.Security;
using MainApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// Oculta o header "Server: Kestrel" para reduzir fingerprinting e suporta lotes de até 30 imagens (150 MB)
const long MaxUploadBodyBytes = 150L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = MaxUploadBodyBytes;
});
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = MaxUploadBodyBytes;
    o.ValueCountLimit = 2048;
});

// Rate Limiting nativo por IP (proteção contra força bruta e abuso)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(
            """{"error":"too_many_requests","message":"Limite de requisições excedido. Tente novamente em instantes."}""",
            token);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    options.AddPolicy("auth", ctx =>
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"auth:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });
});

builder.Services
    .AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

builder.Services.AddOpenApi();

// Política CORS protegida controlada via .env (CORS_ALLOWED_ORIGINS)
var configuredCorsOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? string.Empty)
    .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(o => o.TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        if (configuredCorsOrigins.Length == 0 || configuredCorsOrigins.Contains("*"))
        {
            policy.AllowAnyOrigin()
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        }
        else
        {
            policy.WithOrigins(configuredCorsOrigins)
                  .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
                  .WithHeaders("Authorization", "Content-Type", "X-Admin-Key", "X-Active-Locale", "X-Client-Local-Ip", "Accept", "Origin", "X-Requested-With")
                  .AllowCredentials()
                  .SetPreflightMaxAge(TimeSpan.FromMinutes(10))
                  .WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        }
    });
});

// Configuração OAuth 2.0
builder.Services.Configure<OAuth2Options>(builder.Configuration.GetSection(OAuth2Options.SectionName));
builder.Services.AddSingleton<IOAuthTokenService, OAuthTokenService>();

// Ponte HTTP OAuth 2.0 para a Minimal API (PresetsCatalogApi) + Gateway Unificado + Redis Cache + Stripe Billing
builder.Services.AddHttpClient<IPresetsCatalogBridgeClient, PresetsCatalogBridgeClient>();
builder.Services.Configure<StripeOptions>(builder.Configuration.GetSection(StripeOptions.SectionName));
builder.Services.AddHttpClient<IStripeBillingService, StripeBillingService>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection(GatewayOptions.SectionName));
builder.Services.AddHttpClient("GatewayClient", c => c.Timeout = TimeSpan.FromSeconds(180));
builder.Services.AddHttpClient("GatewayProbe", c => c.Timeout = TimeSpan.FromSeconds(4));
builder.Services.AddSingleton<IPortalAdminSettingsService, PortalAdminSettingsService>();
builder.Services.AddSingleton<IPortalEmailService, PortalEmailService>();
builder.Services.AddSingleton<IPromoCodeService, PromoCodeService>();

var redisOptions = builder.Configuration.GetSection(RedisCacheOptions.SectionName).Get<RedisCacheOptions>()
    ?? new RedisCacheOptions();
builder.Services.AddSingleton(redisOptions);
builder.Services.AddSingleton<IRedisCacheService, RedisCacheService>();

// Armazenamento durável (Cloudflare R2 / staging local) + RabbitMQ Priority Queue & Worker concorrente
var r2Options = builder.Configuration.GetSection(CloudflareR2Options.SectionName).Get<CloudflareR2Options>()
    ?? new CloudflareR2Options();
builder.Services.AddSingleton(r2Options);
builder.Services.AddHttpClient<IObjectStorageService, CloudflareR2StorageService>();

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.AddSingleton<IRabbitMqJobQueueService, RabbitMqJobQueueService>();
builder.Services.AddHostedService<RabbitMqJobWorkerService>();

// IoC - Repositories (PostgreSQL) & Services
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("A string de conexão 'ConnectionStrings:DefaultConnection' não foi definida.");

builder.Services.AddPostgreSqlRepositories(connectionString);
builder.Services.AddServices();

// Autenticação OAuth 2.0 Bearer (JWT)
var oauthOptions = builder.Configuration.GetSection(OAuth2Options.SectionName).Get<OAuth2Options>()
    ?? throw new InvalidOperationException("A seção de configuração 'OAuth2' não foi definida.");

if (string.IsNullOrWhiteSpace(oauthOptions.SecretKey))
    throw new InvalidOperationException("A configuração 'OAuth2:SecretKey' não foi definida.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = oauthOptions.Issuer,
            ValidAudience = oauthOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(oauthOptions.SecretKey))
        };
    });

// Políticas de autorização por escopo OAuth 2.0
builder.Services.AddAuthorization(options =>
{
    foreach (var scope in OAuth2Scopes.All)
    {
        options.AddPolicy(scope, policy =>
            policy.RequireAuthenticatedUser()
                  .RequireAssertion(ctx =>
                      ctx.User.HasClaim("scp", scope) ||
                      ctx.User.HasClaim("http://schemas.microsoft.com/identity/claims/scope", scope) ||
                      ctx.User.FindAll("scope").Any(c =>
                          c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                 .Contains(scope, StringComparer.OrdinalIgnoreCase))));
    }
});

var app = builder.Build();

// Garante a criação das tabelas das entidades e evolução segura de schema no PostgreSQL.
// Também inicializa o ÚNICO usuário Administrador com sua chave exclusiva no banco.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    db.Database.ExecuteSqlRaw("""
        ALTER TABLE IF EXISTS "ProcessedImages" ADD COLUMN IF NOT EXISTS "ThumbnailStorageKey" character varying(500);
        ALTER TABLE IF EXISTS "ProcessedImages" ADD COLUMN IF NOT EXISTS "ZipArchiveStorageKey" character varying(500);
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "CreditRegionLocale" character varying(16);
        CREATE TABLE IF NOT EXISTS "UserAccounts" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Username" character varying(80) NOT NULL,
            "Email" character varying(200) NOT NULL,
            "PasswordHash" character varying(300) NOT NULL,
            "Role" character varying(32) NOT NULL,
            "IsAdmin" boolean NOT NULL,
            "AdminKeyHash" character varying(300),
            "AllowedScopes" character varying(500) NOT NULL,
            "IsActive" boolean NOT NULL,
            "CreatedAtUtc" timestamp with time zone NOT NULL,
            "UpdatedAtUtc" timestamp with time zone
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserAccounts_Username" ON "UserAccounts" ("Username");
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserAccounts_Email" ON "UserAccounts" ("Email");
        DROP INDEX IF EXISTS "IX_UserAccounts_IsAdmin";
        CREATE INDEX IF NOT EXISTS "IX_UserAccounts_IsAdmin" ON "UserAccounts" ("IsAdmin");
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "PlanTier" integer NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "CreditBalance" integer NOT NULL DEFAULT 10;
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "PreferredTheme" character varying(16) NOT NULL DEFAULT 'dark';
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "PreferredLocale" character varying(16) NOT NULL DEFAULT 'pt-BR';
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "GoogleEmail" character varying(200);
        ALTER TABLE IF EXISTS "UserAccounts" ADD COLUMN IF NOT EXISTS "FacebookEmail" character varying(200);
        CREATE INDEX IF NOT EXISTS "IX_UserAccounts_GoogleEmail" ON "UserAccounts" ("GoogleEmail");
        CREATE INDEX IF NOT EXISTS "IX_UserAccounts_FacebookEmail" ON "UserAccounts" ("FacebookEmail");
        UPDATE "UserAccounts" SET "PlanTier" = 1 WHERE "IsAdmin" = true OR "PlanTier" > 1;
        CREATE TABLE IF NOT EXISTS "CreditTransactions" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "UserAccountId" uuid NOT NULL REFERENCES "UserAccounts" ("Id") ON DELETE CASCADE,
            "Type" integer NOT NULL,
            "Amount" integer NOT NULL,
            "BalanceAfter" integer NOT NULL,
            "Reason" character varying(300) NOT NULL,
            "ExternalReference" character varying(150),
            "CreatedAtUtc" timestamp with time zone NOT NULL,
            "UpdatedAtUtc" timestamp with time zone
        );
        CREATE INDEX IF NOT EXISTS "IX_CreditTransactions_UserAccountId" ON "CreditTransactions" ("UserAccountId");
        CREATE INDEX IF NOT EXISTS "IX_CreditTransactions_CreatedAtUtc" ON "CreditTransactions" ("CreatedAtUtc");
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_CreditTransactions_ExternalReference" ON "CreditTransactions" ("ExternalReference") WHERE "ExternalReference" IS NOT NULL;
        CREATE TABLE IF NOT EXISTS "UserLibraryItems" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "UserAccountId" uuid NOT NULL REFERENCES "UserAccounts" ("Id") ON DELETE CASCADE,
            "Category" character varying(64) NOT NULL,
            "FolderName" character varying(120) NOT NULL,
            "SubFolder" character varying(150) NOT NULL,
            "Title" character varying(260) NOT NULL,
            "OperationType" character varying(80) NOT NULL,
            "ChangeDetails" character varying(1000) NOT NULL,
            "SourceService" character varying(32) NOT NULL,
            "ThumbnailStorageKey" character varying(600) NOT NULL,
            "AssetStorageKey" character varying(600) NOT NULL,
            "AssetFileName" character varying(260) NOT NULL,
            "AssetContentType" character varying(120) NOT NULL,
            "IsEcommerceKit" boolean NOT NULL DEFAULT false,
            "Width" integer,
            "Height" integer,
            "ExpiresAtUtc" timestamp with time zone,
            "OwnerHash" character varying(128) NOT NULL DEFAULT '',
            "ContentHash" character varying(128) NOT NULL DEFAULT '',
            "CreatedAtUtc" timestamp with time zone NOT NULL,
            "UpdatedAtUtc" timestamp with time zone
        );
        ALTER TABLE IF EXISTS "UserLibraryItems" ADD COLUMN IF NOT EXISTS "OwnerHash" character varying(128) NOT NULL DEFAULT '';
        ALTER TABLE IF EXISTS "UserLibraryItems" ADD COLUMN IF NOT EXISTS "ContentHash" character varying(128) NOT NULL DEFAULT '';
        CREATE INDEX IF NOT EXISTS "IX_UserLibraryItems_UserAccountId" ON "UserLibraryItems" ("UserAccountId");
        CREATE INDEX IF NOT EXISTS "IX_UserLibraryItems_Category" ON "UserLibraryItems" ("Category");
        CREATE INDEX IF NOT EXISTS "IX_UserLibraryItems_CreatedAtUtc" ON "UserLibraryItems" ("CreatedAtUtc");
        CREATE INDEX IF NOT EXISTS "IX_UserLibraryItems_ExpiresAtUtc" ON "UserLibraryItems" ("ExpiresAtUtc");
        CREATE INDEX IF NOT EXISTS "IX_UserLibraryItems_UserAccountId_ContentHash" ON "UserLibraryItems" ("UserAccountId", "ContentHash");
        CREATE TABLE IF NOT EXISTS "FlyerTemplates" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Category" character varying(80) NOT NULL,
            "CanvasWidth" integer NOT NULL,
            "CanvasHeight" integer NOT NULL,
            "PrimaryColorHex" character varying(24) NOT NULL,
            "SecondaryColorHex" character varying(24) NOT NULL,
            "BackgroundStyle" character varying(400) NOT NULL DEFAULT '',
            "LayerCount" integer NOT NULL DEFAULT 1,
            "SanitizedLayoutJson" text NOT NULL,
            "LayoutSignatureHash" character varying(128) NOT NULL,
            "CreatedAtUtc" timestamp with time zone NOT NULL,
            "UpdatedAtUtc" timestamp with time zone
        );
        CREATE INDEX IF NOT EXISTS "IX_FlyerTemplates_Category" ON "FlyerTemplates" ("Category");
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_FlyerTemplates_LayoutSignatureHash" ON "FlyerTemplates" ("LayoutSignatureHash");
        CREATE TABLE IF NOT EXISTS "PortalSettings" (
            "Key" character varying(100) NOT NULL PRIMARY KEY,
            "JsonValue" text NOT NULL,
            "UpdatedAtUtc" timestamp with time zone NOT NULL
        );
        CREATE TABLE IF NOT EXISTS "PromoCodes" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "Code" character varying(64) NOT NULL,
            "InfluencerName" character varying(120) NOT NULL,
            "CreditsAmount" integer NOT NULL,
            "MaxRedemptions" integer,
            "TimesRedeemed" integer NOT NULL DEFAULT 0,
            "IsActive" boolean NOT NULL DEFAULT true,
            "ExpiresAtUtc" timestamp with time zone,
            "CreatedAtUtc" timestamp with time zone NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_PromoCodes_Code" ON "PromoCodes" (UPPER("Code"));
        CREATE TABLE IF NOT EXISTS "PromoCodeRedemptions" (
            "Id" uuid NOT NULL PRIMARY KEY,
            "PromoCodeId" uuid NOT NULL REFERENCES "PromoCodes" ("Id") ON DELETE CASCADE,
            "Code" character varying(64) NOT NULL,
            "UserAccountId" uuid NOT NULL REFERENCES "UserAccounts" ("Id") ON DELETE CASCADE,
            "PublicIp" character varying(128) NOT NULL,
            "LocalIp" character varying(128),
            "CreditsGranted" integer NOT NULL,
            "RedeemedAtUtc" timestamp with time zone NOT NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_PromoCodeRedemptions_UserAccountId" ON "PromoCodeRedemptions" ("UserAccountId");
        CREATE INDEX IF NOT EXISTS "IX_PromoCodeRedemptions_PublicIp" ON "PromoCodeRedemptions" (LOWER("PublicIp"));
        CREATE INDEX IF NOT EXISTS "IX_PromoCodeRedemptions_LocalIp" ON "PromoCodeRedemptions" (LOWER("LocalIp")) WHERE "LocalIp" IS NOT NULL;
        """);

    var portalSettings = app.Services.GetRequiredService<IPortalAdminSettingsService>();
    await portalSettings.LoadFromDatabaseAsync();

    var userRepo = scope.ServiceProvider.GetRequiredService<IUserAccountRepository>();
    var creditTxRepo = scope.ServiceProvider.GetRequiredService<ICreditTransactionRepository>();
    var namedAdminsSection = app.Configuration.GetSection("AdminBootstrap:Users").GetChildren().ToList();
    var allAdminScopes = string.Join(' ', OAuth2Scopes.All);
    var sharedAdminKey = !string.IsNullOrWhiteSpace(oauthOptions.AdminApiKey)
        ? oauthOptions.AdminApiKey
        : "MYIMGTOOLS_ADMIN_KEY";

    // Remove contas admin anteriores/legadas que não pertençam à lista oficial do .env (Rodrigo Sedrez e Gabriela Sedrez)
    var allowedAdminEmails = namedAdminsSection
        .Select(s => s["Email"]?.Trim().ToLowerInvariant())
        .Where(e => !string.IsNullOrWhiteSpace(e))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    if (allowedAdminEmails.Count > 0)
    {
        var allUsers = await userRepo.GetAllAsync();
        foreach (var legacyAdmin in allUsers.Where(u => u.IsAdmin && !allowedAdminEmails.Contains(u.Email.ToLowerInvariant())))
        {
            await userRepo.DeleteAsync(legacyAdmin);
        }
    }

    // Bootstrap dos Administradores oficiais (Rodrigo Sedrez e Gabriela Sedrez) com 2.000 créditos mensais e senhas 32 chars do .env
    foreach (var admSec in namedAdminsSection)
    {
        var admUser = admSec["Username"]?.Trim();
        var admEmail = admSec["Email"]?.Trim();
        var admPass = admSec["Password"]?.Trim();
        var admCredits = int.TryParse(admSec["MonthlyCredits"], out var mc) && mc > 0 ? mc : 2000;

        if (string.IsNullOrWhiteSpace(admUser) || string.IsNullOrWhiteSpace(admEmail) || string.IsNullOrWhiteSpace(admPass))
            continue;

        var existingAdmin = await userRepo.GetByEmailAsync(admEmail) ?? await userRepo.GetByUsernameAsync(admUser);
        if (existingAdmin is null)
        {
            var createdAdmin = new UserAccount(
                username: admUser,
                email: admEmail,
                passwordHash: PasswordHasher.Hash(admPass),
                isAdmin: true,
                allowedScopes: allAdminScopes,
                adminKeyHash: PasswordHasher.Hash(sharedAdminKey),
                planTier: Domain.Enums.UserPlanTier.Paid,
                initialCredits: admCredits);

            await userRepo.AddAsync(createdAdmin);

            var grantTx = new CreditTransaction(
                createdAdmin.Id,
                Domain.Enums.CreditTransactionType.SubscriptionGrant,
                admCredits,
                createdAdmin.CreditBalance,
                $"Plano Máximo Admin ({admCredits} créditos mensais)",
                $"admin_bootstrap:{createdAdmin.Id:N}:{DateTime.UtcNow:yyyyMM}");
            await creditTxRepo.AddAsync(grantTx);
        }
        else
        {
            // Sincroniza a senha do .env caso o admin a tenha alterado lá, e garante cota mensal de 2.000 créditos
            var changed = false;
            if (!PasswordHasher.Verify(admPass, existingAdmin.PasswordHash))
            {
                existingAdmin.UpdatePasswordHash(PasswordHasher.Hash(admPass));
                changed = true;
            }
            if (existingAdmin.PlanTier != Domain.Enums.UserPlanTier.Paid)
            {
                existingAdmin.UpdatePlanTier(Domain.Enums.UserPlanTier.Paid);
                changed = true;
            }
            if (existingAdmin.CreditBalance < admCredits)
            {
                var monthKey = DateTime.UtcNow.ToString("yyyyMM");
                var monthRef = $"admin_monthly:{existingAdmin.Id:N}:{monthKey}";
                var bootstrapMonthRef = $"admin_bootstrap:{existingAdmin.Id:N}:{monthKey}";
                var alreadyGrantedThisMonth =
                    await creditTxRepo.ExistsByExternalReferenceAsync(monthRef) ||
                    await creditTxRepo.ExistsByExternalReferenceAsync(bootstrapMonthRef);
                if (!alreadyGrantedThisMonth)
                {
                    var delta = admCredits - existingAdmin.CreditBalance;
                    var refillTx = existingAdmin.AddCredits(
                        delta,
                        Domain.Enums.CreditTransactionType.SubscriptionGrant,
                        $"Renovação mensal Admin Máximo ({admCredits} créditos/mês)",
                        monthRef);
                    await creditTxRepo.AddAsync(refillTx);
                    changed = true;
                }
            }
            if (changed)
            {
                await userRepo.UpdateAsync(existingAdmin);
            }
        }
    }
}

// Header de versionamento + UTF-8 global + Security Headers (OWASP Hardening) em todas as respostas da MainApi
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        if (!string.IsNullOrWhiteSpace(ctx.Response.ContentType) &&
            !ctx.Response.ContentType.Contains("charset=", StringComparison.OrdinalIgnoreCase) &&
            (ctx.Response.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) ||
             ctx.Response.ContentType.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase) ||
             ctx.Response.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.ContentType = $"{ctx.Response.ContentType}; charset=utf-8";
        }
        ctx.Response.Headers["X-Api-Version"] = "1.0";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' blob: data:; style-src 'self' 'unsafe-inline'; script-src 'self'";
        ctx.Response.Headers.Remove("Server");
        return Task.CompletedTask;
    });
    await next();
});

app.UseCors("FrontendPolicy");
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Logger.LogInformation(
    "CORS FrontendPolicy ativo. Modo: {Mode}. Origens permitidas: {Origins}",
    configuredCorsOrigins.Length == 0 || configuredCorsOrigins.Contains("*") ? "ABERTO (*)" : "PROTEGIDO (Restrito)",
    configuredCorsOrigins.Length == 0 ? "*" : string.Join(", ", configuredCorsOrigins));

// Interface visual própria desabilitada temporariamente para testes de segurança da API
// app.UseDefaultFiles();
// app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();
