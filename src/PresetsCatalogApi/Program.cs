using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using PresetsCatalogApi.Models;
using PresetsCatalogApi.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.Configure<AiCollectorOptions>(builder.Configuration.GetSection(AiCollectorOptions.SectionName));
builder.Services.Configure<JwtValidationOptions>(builder.Configuration.GetSection(JwtValidationOptions.SectionName));

builder.Services.AddSingleton<IAiRuntimeConfig, AiRuntimeConfig>();
builder.Services.AddSingleton<IPortalRegistry>(_ => new PortalRegistry(Path.Combine(AppContext.BaseDirectory, "data", "portals-registry.json")));
builder.Services.AddSingleton<IProposalStore, ProposalStore>();
builder.Services.AddHttpClient<IMainApiClient, MainApiClient>();
builder.Services.AddHttpClient<IAiPresetCollector, GeminiAiPresetCollector>();
builder.Services.AddScoped<IAiCatalogOrchestrator, AiCatalogOrchestrator>();
builder.Services.AddSingleton<ScheduledAiCatalogSyncService>();
builder.Services.AddSingleton<IScheduleState>(sp => sp.GetRequiredService<ScheduledAiCatalogSyncService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ScheduledAiCatalogSyncService>());

// CORS padronizado para comunicação com Front-Ends e Gateway
var catalogCorsOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? "*")
    .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
    {
        if (catalogCorsOrigins.Length == 0 || catalogCorsOrigins.Contains("*"))
            policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
        else
            policy.WithOrigins(catalogCorsOrigins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("X-Cache", "X-Api-Version", "Content-Disposition");
    });
});

// Proteção OAuth 2.0 Bearer (JWT) compartilhada com a MainApi
var jwtOptions = builder.Configuration.GetSection(JwtValidationOptions.SectionName).Get<JwtValidationOptions>()
    ?? throw new InvalidOperationException("A seção 'OAuth2' não foi configurada.");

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
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SecretKey))
        };
    });

builder.Services.AddAuthorization(options =>
{
    foreach (var scope in new[] { "presets.read", "presets.write" })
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

var startedAtUtc = DateTime.UtcNow;
var app = builder.Build();

// Middleware de versionamento v1 (/api/v1/... + header X-Api-Version)
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        ctx.Response.Headers["X-Api-Version"] = "1.0";
        return Task.CompletedTask;
    });
    if (ctx.Request.Path.StartsWithSegments("/api/v1", out var remainder))
    {
        ctx.Request.Path = remainder.HasValue ? remainder : "/";
    }
    await next();
});

app.UseRouting();
app.UseCors("FrontendPolicy");
// Front-end estático desabilitado temporariamente para testes de segurança
// app.UseDefaultFiles();
// app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Health check público (/api/v1/health e /health)
app.MapGet("/health", (IAiRuntimeConfig aiConfig) => Results.Ok(new
{
    service = "PresetsCatalogApi",
    apiVersion = "v1",
    mode = "AI-Powered",
    provider = aiConfig.Provider,
    model = aiConfig.Model,
    aiConfigured = aiConfig.IsConfigured,
    status = "Healthy",
    startedAtUtc,
    uptimeSeconds = Math.Round((DateTime.UtcNow - startedAtUtc).TotalSeconds, 1),
    timestampUtc = DateTime.UtcNow
}));

// Proxy OAuth 2.0 para a interface visual obter token na MainApi sem erro de CORS
app.MapPost("/auth/token", async (
    HttpRequest httpRequest,
    IHttpClientFactory httpClientFactory,
    IOptions<AiCollectorOptions> options,
    CancellationToken cancellationToken) =>
{
    using var reader = new StreamReader(httpRequest.Body);
    var rawJson = await reader.ReadToEndAsync(cancellationToken);

    var client = httpClientFactory.CreateClient();
    var targetUrl = $"{options.Value.MainApiBaseUrl.TrimEnd('/')}/oauth/token";

    using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
    using var response = await client.PostAsync(targetUrl, content, cancellationToken);
    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

    return Results.Content(responseBody, "application/json", Encoding.UTF8, (int)response.StatusCode);
});

// Status e configuração da IA
var aiGroup = app.MapGroup("/ai");

aiGroup.MapGet("/status", (
    IAiRuntimeConfig aiConfig,
    IPortalRegistry portalRegistry,
    IProposalStore proposalStore,
    IScheduleState scheduleState,
    IOptions<AiCollectorOptions> options) =>
{
    var portals = portalRegistry.GetAll();
    var proposals = proposalStore.GetAll();

    return Results.Ok(new
    {
        provider = aiConfig.Provider,
        model = aiConfig.Model,
        aiConfigured = aiConfig.IsConfigured,
        mainApiBaseUrl = options.Value.MainApiBaseUrl,
        schedule = new
        {
            enabled = scheduleState.Enabled,
            intervalDays = scheduleState.IntervalDays,
            nextRunUtc = scheduleState.NextRunUtc,
            lastRunUtc = scheduleState.LastRunUtc,
            serverUtc = DateTime.UtcNow
        },
        portals = new
        {
            total = portals.Count,
            enabled = portals.Count(p => p.Enabled)
        },
        proposals = new
        {
            total = proposals.Count,
            pending = proposals.Count(p => p.Status == ProposalStatus.Pending),
            approved = proposals.Count(p => p.Status == ProposalStatus.Approved),
            rejected = proposals.Count(p => p.Status == ProposalStatus.Rejected)
        },
        lastReport = proposalStore.LastReport
    });
}).RequireAuthorization("presets.read");

aiGroup.MapPost("/config", (UpdateAiConfigRequest request, IAiRuntimeConfig aiConfig) =>
{
    aiConfig.Update(request.ApiKey, request.Model);
    return Results.Ok(new
    {
        provider = aiConfig.Provider,
        model = aiConfig.Model,
        aiConfigured = aiConfig.IsConfigured
    });
}).RequireAuthorization("presets.write");

aiGroup.MapPost("/analyze", async (
    AnalyzePortalsRequest? request,
    IAiCatalogOrchestrator orchestrator,
    IScheduleState scheduleState,
    CancellationToken cancellationToken) =>
{
    var report = await orchestrator.AnalyzeAsync(
        request?.PortalId,
        request?.AutoPublish ?? true,
        cancellationToken);
    scheduleState.MarkRunCompleted(DateTime.UtcNow);
    return Results.Ok(report);
}).RequireAuthorization("presets.write");

// CRUD de Portais de E-commerce para análise pela IA
var portalsGroup = app.MapGroup("/portals");

portalsGroup.MapGet("/", (IPortalRegistry registry) => Results.Ok(registry.GetAll()))
    .RequireAuthorization("presets.read");

portalsGroup.MapGet("/{id:guid}/details", async (
    Guid id,
    IPortalRegistry registry,
    IProposalStore proposalStore,
    IMainApiClient mainApiClient,
    CancellationToken cancellationToken) =>
{
    var portal = registry.GetById(id);
    if (portal is null)
        return Results.NotFound();

    IReadOnlyList<Aplication.DTOs.PlatformPresets.PlatformPresetResponse> publishedPresets = [];
    string? mainApiWarning = null;
    try
    {
        publishedPresets = await mainApiClient.GetPresetsByPortalAsync(portal.Name, cancellationToken);
    }
    catch (Exception ex)
    {
        mainApiWarning = $"Não foi possível consultar os presets publicados na MainApi: {ex.Message}";
    }

    var portalProposals = proposalStore.GetAll()
        .Where(p => p.PortalId == portal.Id || string.Equals(p.PortalName, portal.Name, StringComparison.OrdinalIgnoreCase))
        .ToList();

    var lastAnalysis = proposalStore.LastReport?.PortalResults
        .FirstOrDefault(r => r.PortalId == portal.Id);

    return Results.Ok(new
    {
        portal,
        publishedPresetsCount = publishedPresets.Count,
        publishedPresets,
        proposalsCount = portalProposals.Count,
        proposals = portalProposals,
        lastAnalysis,
        mainApiWarning
    });
}).RequireAuthorization("presets.read");

portalsGroup.MapPost("/", (CreatePortalRequest request, IPortalRegistry registry) =>
{
    if (string.IsNullOrWhiteSpace(request.Name))
        return Results.BadRequest(new { message = "O nome do portal é obrigatório." });

    var created = registry.Add(request);
    return Results.Created($"/portals/{created.Id}", created);
}).RequireAuthorization("presets.write");

portalsGroup.MapPatch("/{id:guid}/toggle", (Guid id, IPortalRegistry registry) =>
{
    var updated = registry.Toggle(id);
    return updated is null ? Results.NotFound() : Results.Ok(updated);
}).RequireAuthorization("presets.write");

portalsGroup.MapDelete("/{id:guid}", (Guid id, IPortalRegistry registry) =>
{
    return registry.Remove(id) ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization("presets.write");

portalsGroup.MapDelete("/by-name/{name}", (string name, IPortalRegistry registry) =>
{
    var removed = registry.RemoveByName(Uri.UnescapeDataString(name));
    return Results.Ok(new { removedCount = removed });
}).RequireAuthorization("presets.write");

// Propostas geradas pela IA
var proposalsGroup = app.MapGroup("/proposals");

proposalsGroup.MapGet("/", (ProposalStatus? status, IProposalStore store) =>
    Results.Ok(store.GetAll(status)))
    .RequireAuthorization("presets.read");

proposalsGroup.MapPost("/{id:guid}/approve", async (
    Guid id,
    IAiCatalogOrchestrator orchestrator,
    CancellationToken cancellationToken) =>
{
    var updated = await orchestrator.ApproveProposalAsync(id, cancellationToken);
    return updated is null ? Results.NotFound() : Results.Ok(updated);
}).RequireAuthorization("presets.write");

proposalsGroup.MapPost("/approve-all", async (
    Guid? portalId,
    IAiCatalogOrchestrator orchestrator,
    CancellationToken cancellationToken) =>
{
    var approved = await orchestrator.ApproveAllPendingAsync(portalId, cancellationToken);
    return Results.Ok(new { approvedCount = approved.Count, proposals = approved });
}).RequireAuthorization("presets.write");

proposalsGroup.MapPost("/{id:guid}/reject", (Guid id, IAiCatalogOrchestrator orchestrator) =>
{
    var updated = orchestrator.RejectProposal(id);
    return updated is null ? Results.NotFound() : Results.Ok(updated);
}).RequireAuthorization("presets.write");

app.Run();
