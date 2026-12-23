using System.Net;
using Domain.Enums;
using Domain.Repositories;
using Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace MainApi.Services;

public sealed record PromoCodeDto(
    Guid Id,
    string Code,
    string InfluencerName,
    int CreditsAmount,
    int? MaxRedemptions,
    int TimesRedeemed,
    bool IsActive,
    DateTime? ExpiresAtUtc,
    DateTime CreatedAtUtc);

public sealed record UserPromoStatusDto(
    bool HasRedeemed,
    string? RedeemedCode,
    int PromotionalCredits,
    DateTime? RedeemedAtUtc,
    bool IsEligible,
    string? IneligibleReason);

public sealed record PromoRedeemResult(
    bool Succeeded,
    int StatusCode,
    string Message,
    string? Code = null,
    int CreditsGranted = 0,
    int NewBalance = 0);

public interface IPromoCodeService
{
    Task<IReadOnlyList<PromoCodeDto>> ListAllAsync(CancellationToken ct = default);
    Task<PromoCodeDto> CreateAsync(string code, string influencerName, int creditsAmount, int? maxRedemptions, DateTime? expiresAtUtc, CancellationToken ct = default);
    Task<PromoCodeDto?> ToggleActiveAsync(Guid id, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<UserPromoStatusDto> GetUserStatusAsync(Guid userId, CancellationToken ct = default);
    Task<PromoRedeemResult> RedeemAsync(Guid userId, string rawCode, string? publicIp, string? localIp, CancellationToken ct = default);
}

public sealed class PromoCodeService : IPromoCodeService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private static readonly SemaphoreSlim RedeemLock = new(1, 1);

    public PromoCodeService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    private static string NormalizeCode(string raw) =>
        new string((raw ?? string.Empty).Trim().ToUpperInvariant().Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());

    private static string? NormalizeIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var candidate = raw.Split(',')[0].Trim();
        if (IPAddress.TryParse(candidate, out var ip))
            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
        return candidate.Length <= 120 ? candidate : candidate[..120];
    }

    public async Task<IReadOnlyList<PromoCodeDto>> ListAllAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Id", "Code", "InfluencerName", "CreditsAmount", "MaxRedemptions", "TimesRedeemed", "IsActive", "ExpiresAtUtc", "CreatedAtUtc"
            FROM "PromoCodes"
            ORDER BY "CreatedAtUtc" DESC;
            """;

        var list = new List<PromoCodeDto>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new PromoCodeDto(
                Id: reader.GetGuid(0),
                Code: reader.GetString(1),
                InfluencerName: reader.GetString(2),
                CreditsAmount: reader.GetInt32(3),
                MaxRedemptions: reader.IsDBNull(4) ? null : reader.GetInt32(4),
                TimesRedeemed: reader.GetInt32(5),
                IsActive: reader.GetBoolean(6),
                ExpiresAtUtc: reader.IsDBNull(7) ? null : reader.GetDateTime(7),
                CreatedAtUtc: reader.GetDateTime(8)));
        }
        return list;
    }

    public async Task<PromoCodeDto> CreateAsync(
        string code,
        string influencerName,
        int creditsAmount,
        int? maxRedemptions,
        DateTime? expiresAtUtc,
        CancellationToken ct = default)
    {
        var normCode = NormalizeCode(code);
        if (normCode.Length < 3 || normCode.Length > 40)
            throw new ArgumentException("O código promocional deve ter entre 3 e 40 caracteres (letras, números, - ou _).");

        var normInfluencer = string.IsNullOrWhiteSpace(influencerName) ? "Influenciador" : influencerName.Trim();
        if (normInfluencer.Length > 120) normInfluencer = normInfluencer[..120];

        var credits = Math.Clamp(creditsAmount, 1, 50000);
        int? maxRed = maxRedemptions is > 0 ? maxRedemptions : null;
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = """SELECT COUNT(1) FROM "PromoCodes" WHERE UPPER("Code") = @c;""";
        AddParam(checkCmd, "@c", normCode);
        var exists = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(ct)) > 0;
        if (exists)
            throw new InvalidOperationException($"O código promocional '{normCode}' já existe.");

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "PromoCodes" ("Id", "Code", "InfluencerName", "CreditsAmount", "MaxRedemptions", "TimesRedeemed", "IsActive", "ExpiresAtUtc", "CreatedAtUtc")
            VALUES (@id, @code, @inf, @cr, @maxr, 0, true, @exp, @now);
            """;
        AddParam(cmd, "@id", id);
        AddParam(cmd, "@code", normCode);
        AddParam(cmd, "@inf", normInfluencer);
        AddParam(cmd, "@cr", credits);
        AddParam(cmd, "@maxr", (object?)maxRed ?? DBNull.Value);
        AddParam(cmd, "@exp", (object?)expiresAtUtc?.ToUniversalTime() ?? DBNull.Value);
        AddParam(cmd, "@now", now);

        await cmd.ExecuteNonQueryAsync(ct);
        return new PromoCodeDto(id, normCode, normInfluencer, credits, maxRed, 0, true, expiresAtUtc?.ToUniversalTime(), now);
    }

    public async Task<PromoCodeDto?> ToggleActiveAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE "PromoCodes"
            SET "IsActive" = NOT "IsActive"
            WHERE "Id" = @id
            RETURNING "Id", "Code", "InfluencerName", "CreditsAmount", "MaxRedemptions", "TimesRedeemed", "IsActive", "ExpiresAtUtc", "CreatedAtUtc";
            """;
        AddParam(cmd, "@id", id);

        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new PromoCodeDto(
            Id: reader.GetGuid(0),
            Code: reader.GetString(1),
            InfluencerName: reader.GetString(2),
            CreditsAmount: reader.GetInt32(3),
            MaxRedemptions: reader.IsDBNull(4) ? null : reader.GetInt32(4),
            TimesRedeemed: reader.GetInt32(5),
            IsActive: reader.GetBoolean(6),
            ExpiresAtUtc: reader.IsDBNull(7) ? null : reader.GetDateTime(7),
            CreatedAtUtc: reader.GetDateTime(8));
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """DELETE FROM "PromoCodes" WHERE "Id" = @id;""";
        AddParam(cmd, "@id", id);
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        return affected > 0;
    }

    public async Task<UserPromoStatusDto> GetUserStatusAsync(Guid userId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.UserAccounts.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return new UserPromoStatusDto(false, null, 0, null, false, "Conta não encontrada.");

        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT "Code", "CreditsGranted", "RedeemedAtUtc"
                FROM "PromoCodeRedemptions"
                WHERE "UserAccountId" = @uid
                ORDER BY "RedeemedAtUtc" DESC
                LIMIT 1;
                """;
            AddParam(cmd, "@uid", userId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                return new UserPromoStatusDto(
                    HasRedeemed: true,
                    RedeemedCode: reader.GetString(0),
                    PromotionalCredits: reader.GetInt32(1),
                    RedeemedAtUtc: reader.GetDateTime(2),
                    IsEligible: false,
                    IneligibleReason: "Esta conta já utilizou um código promocional.");
            }
        }

        if (user.PlanTier == UserPlanTier.Paid)
        {
            return new UserPromoStatusDto(
                HasRedeemed: false,
                RedeemedCode: null,
                PromotionalCredits: 0,
                RedeemedAtUtc: null,
                IsEligible: false,
                IneligibleReason: "Códigos promocionais são válidos apenas para contas que ainda não contrataram plano.");
        }

        var hasPaidHistory = await db.CreditTransactions
            .AsNoTracking()
            .AnyAsync(t => t.UserAccountId == userId &&
                (t.Type == CreditTransactionType.Purchase || t.Type == CreditTransactionType.SubscriptionGrant), ct);

        if (hasPaidHistory)
        {
            return new UserPromoStatusDto(
                HasRedeemed: false,
                RedeemedCode: null,
                PromotionalCredits: 0,
                RedeemedAtUtc: null,
                IsEligible: false,
                IneligibleReason: "Códigos promocionais não podem ser aplicados após compra de créditos ou assinatura.");
        }

        return new UserPromoStatusDto(
            HasRedeemed: false,
            RedeemedCode: null,
            PromotionalCredits: 0,
            RedeemedAtUtc: null,
            IsEligible: true,
            IneligibleReason: null);
    }

    public async Task<PromoRedeemResult> RedeemAsync(
        Guid userId,
        string rawCode,
        string? publicIp,
        string? localIp,
        CancellationToken ct = default)
    {
        var normCode = NormalizeCode(rawCode);
        if (normCode.Length < 3)
            return new PromoRedeemResult(false, StatusCodes.Status400BadRequest, "Informe um código promocional válido.");

        var normPublicIp = NormalizeIp(publicIp) ?? "unknown";
        var normLocalIp = NormalizeIp(localIp);

        await RedeemLock.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userRepo = scope.ServiceProvider.GetRequiredService<IUserAccountRepository>();
            var creditRepo = scope.ServiceProvider.GetRequiredService<ICreditTransactionRepository>();

            var user = await userRepo.GetByIdAsync(userId, ct);
            if (user is null || !user.IsActive)
                return new PromoRedeemResult(false, StatusCodes.Status404NotFound, "Conta de usuário não encontrada ou inativa.");

            // Regra 1: Não permite se já contratou plano ou já comprou créditos
            if (user.PlanTier == UserPlanTier.Paid)
            {
                return new PromoRedeemResult(
                    false,
                    StatusCodes.Status409Conflict,
                    "Códigos promocionais são válidos apenas para contas que ainda não contrataram plano ou compraram créditos.");
            }

            var hasBoughtBefore = await db.CreditTransactions
                .AsNoTracking()
                .AnyAsync(t => t.UserAccountId == userId &&
                    (t.Type == CreditTransactionType.Purchase || t.Type == CreditTransactionType.SubscriptionGrant), ct);

            if (hasBoughtBefore)
            {
                return new PromoRedeemResult(
                    false,
                    StatusCodes.Status409Conflict,
                    "Esta conta já realizou compra de créditos ou contratou plano, não sendo elegível para código promocional.");
            }

            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(ct);

            // Regra 2: Busca o código promocional
            Guid promoId;
            string promoCode;
            string influencerName;
            int creditsAmount;
            int? maxRedemptions;
            int timesRedeemed;
            bool isActive;
            DateTime? expiresAtUtc;

            using (var findCmd = conn.CreateCommand())
            {
                findCmd.CommandText = """
                    SELECT "Id", "Code", "InfluencerName", "CreditsAmount", "MaxRedemptions", "TimesRedeemed", "IsActive", "ExpiresAtUtc"
                    FROM "PromoCodes"
                    WHERE UPPER("Code") = @c
                    LIMIT 1;
                    """;
                AddParam(findCmd, "@c", normCode);
                using var r = await findCmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct))
                    return new PromoRedeemResult(false, StatusCodes.Status404NotFound, "Código promocional inválido ou não encontrado.");

                promoId = r.GetGuid(0);
                promoCode = r.GetString(1);
                influencerName = r.GetString(2);
                creditsAmount = r.GetInt32(3);
                maxRedemptions = r.IsDBNull(4) ? null : r.GetInt32(4);
                timesRedeemed = r.GetInt32(5);
                isActive = r.GetBoolean(6);
                expiresAtUtc = r.IsDBNull(7) ? null : r.GetDateTime(7);
            }

            if (!isActive)
                return new PromoRedeemResult(false, StatusCodes.Status409Conflict, "Este código promocional está pausado ou encerrado.");

            if (expiresAtUtc.HasValue && expiresAtUtc.Value <= DateTime.UtcNow)
                return new PromoRedeemResult(false, StatusCodes.Status409Conflict, "Este código promocional já expirou.");

            if (maxRedemptions.HasValue && timesRedeemed >= maxRedemptions.Value)
                return new PromoRedeemResult(false, StatusCodes.Status409Conflict, "Este código promocional atingiu o limite máximo de resgates.");

            // Regra 3: Somente 1 vez por conta
            using (var acctCmd = conn.CreateCommand())
            {
                acctCmd.CommandText = """SELECT COUNT(1) FROM "PromoCodeRedemptions" WHERE "UserAccountId" = @uid;""";
                AddParam(acctCmd, "@uid", userId);
                if (Convert.ToInt64(await acctCmd.ExecuteScalarAsync(ct)) > 0)
                {
                    return new PromoRedeemResult(
                        false,
                        StatusCodes.Status409Conflict,
                        "Esta conta já utilizou um código promocional anteriormente.");
                }
            }

            // Regra 4: Somente 1 vez por IP público
            if (!string.IsNullOrWhiteSpace(normPublicIp) && !string.Equals(normPublicIp, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                using var pubIpCmd = conn.CreateCommand();
                pubIpCmd.CommandText = """SELECT COUNT(1) FROM "PromoCodeRedemptions" WHERE LOWER("PublicIp") = LOWER(@pip);""";
                AddParam(pubIpCmd, "@pip", normPublicIp);
                if (Convert.ToInt64(await pubIpCmd.ExecuteScalarAsync(ct)) > 0)
                {
                    return new PromoRedeemResult(
                        false,
                        StatusCodes.Status409Conflict,
                        "Um código promocional já foi resgatado a partir deste IP público.");
                }
            }

            // Regra 5: Somente 1 vez por IP local (quando informado/detectado)
            if (!string.IsNullOrWhiteSpace(normLocalIp))
            {
                using var locIpCmd = conn.CreateCommand();
                locIpCmd.CommandText = """SELECT COUNT(1) FROM "PromoCodeRedemptions" WHERE LOWER("LocalIp") = LOWER(@lip);""";
                AddParam(locIpCmd, "@lip", normLocalIp);
                if (Convert.ToInt64(await locIpCmd.ExecuteScalarAsync(ct)) > 0)
                {
                    return new PromoRedeemResult(
                        false,
                        StatusCodes.Status409Conflict,
                        "Um código promocional já foi resgatado a partir deste IP local.");
                }
            }

            // Credita como "Créditos Promocionais" na conta do usuário
            var extRef = $"promo:{promoCode}:{user.Id:N}";
            var reason = $"Créditos promocionais ({promoCode} · {influencerName})";
            var tx = user.AddCredits(creditsAmount, CreditTransactionType.AdminAdjustment, reason, extRef);
            await userRepo.UpdateAsync(user, ct);
            await creditRepo.AddAsync(tx, ct);

            // Registra resgate para bloqueio de reuso por conta / IP público / IP local
            using (var insCmd = conn.CreateCommand())
            {
                insCmd.CommandText = """
                    INSERT INTO "PromoCodeRedemptions" ("Id", "PromoCodeId", "Code", "UserAccountId", "PublicIp", "LocalIp", "CreditsGranted", "RedeemedAtUtc")
                    VALUES (@id, @pid, @code, @uid, @pip, @lip, @cr, @now);
                    UPDATE "PromoCodes" SET "TimesRedeemed" = "TimesRedeemed" + 1 WHERE "Id" = @pid;
                    """;
                AddParam(insCmd, "@id", Guid.NewGuid());
                AddParam(insCmd, "@pid", promoId);
                AddParam(insCmd, "@code", promoCode);
                AddParam(insCmd, "@uid", userId);
                AddParam(insCmd, "@pip", normPublicIp);
                AddParam(insCmd, "@lip", (object?)normLocalIp ?? DBNull.Value);
                AddParam(insCmd, "@cr", creditsAmount);
                AddParam(insCmd, "@now", DateTime.UtcNow);
                await insCmd.ExecuteNonQueryAsync(ct);
            }

            return new PromoRedeemResult(
                Succeeded: true,
                StatusCode: StatusCodes.Status200OK,
                Message: $"Código '{promoCode}' aplicado! +{creditsAmount} créditos promocionais adicionados à sua conta.",
                Code: promoCode,
                CreditsGranted: creditsAmount,
                NewBalance: user.CreditBalance);
        }
        finally
        {
            RedeemLock.Release();
        }
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
