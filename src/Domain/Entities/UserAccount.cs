using Domain.Common;
using Domain.Enums;

namespace Domain.Entities;

public class UserAccount : EntityBase
{
    public string Username { get; private set; } = string.Empty;
    public string Email { get; private set; } = string.Empty;
    public string PasswordHash { get; private set; } = string.Empty;
    public string Role { get; private set; } = "User";
    public bool IsAdmin { get; private set; }
    public string? AdminKeyHash { get; private set; }
    public string AllowedScopes { get; private set; } = string.Empty;
    public UserPlanTier PlanTier { get; private set; } = UserPlanTier.Free;
    public int CreditBalance { get; private set; }
    public string PreferredTheme { get; private set; } = "dark";
    public string PreferredLocale { get; private set; } = "pt-BR";
    public string? CreditRegionLocale { get; private set; }
    public string? GoogleEmail { get; private set; }
    public string? FacebookEmail { get; private set; }
    public bool IsActive { get; private set; } = true;

    protected UserAccount() { }

    public UserAccount(
        string username,
        string email,
        string passwordHash,
        bool isAdmin,
        string allowedScopes,
        string? adminKeyHash = null,
        Guid? fixedId = null,
        UserPlanTier? planTier = null,
        int? initialCredits = null)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Username é obrigatório.", nameof(username));

        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Email é obrigatório.", nameof(email));

        if (string.IsNullOrWhiteSpace(passwordHash))
            throw new ArgumentException("PasswordHash é obrigatório.", nameof(passwordHash));

        if (isAdmin && string.IsNullOrWhiteSpace(adminKeyHash))
            throw new ArgumentException("Somente o usuário Admin possui AdminKeyHash.", nameof(adminKeyHash));

        if (!isAdmin && !string.IsNullOrWhiteSpace(adminKeyHash))
            throw new InvalidOperationException("Usuários comuns não podem receber chave de Admin.");

        if (fixedId.HasValue && fixedId.Value != Guid.Empty)
            Id = fixedId.Value;

        Username = username.Trim();
        Email = email.Trim().ToLowerInvariant();
        PasswordHash = passwordHash;
        IsAdmin = isAdmin;
        Role = isAdmin ? "Admin" : "User";
        AdminKeyHash = isAdmin ? adminKeyHash : null;
        AllowedScopes = string.IsNullOrWhiteSpace(allowedScopes)
            ? "media.read media.write presets.read jobs.read jobs.write images.read images.write"
            : allowedScopes.Trim();
        PlanTier = planTier ?? (isAdmin ? UserPlanTier.Paid : UserPlanTier.Free);
        var startingCredits = initialCredits ?? PlanTier.DefaultInitialCredits();
        if (startingCredits < 0)
            throw new ArgumentOutOfRangeException(nameof(initialCredits), "O saldo inicial de créditos não pode ser negativo.");

        CreditBalance = startingCredits;
        IsActive = true;
    }

    public void UpdatePlanTier(UserPlanTier newPlan)
    {
        PlanTier = newPlan;
        MarkAsUpdated();
    }

    public void BindCreditRegionLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return;
        var norm = locale.Trim();
        if (norm is not ("en-US" or "pt-BR" or "es-419"))
            return;
        CreditRegionLocale = norm;
        MarkAsUpdated();
    }

    public void UpdateIdentity(string? username, string? email)
    {
        if (!string.IsNullOrWhiteSpace(username))
            Username = username.Trim();
        if (!string.IsNullOrWhiteSpace(email))
            Email = email.Trim().ToLowerInvariant();
        MarkAsUpdated();
    }

    public void UpdatePreferences(string? theme, string? locale = null)
    {
        if (!string.IsNullOrWhiteSpace(theme))
        {
            var normalizedTheme = theme.Trim().ToLowerInvariant();
            if (normalizedTheme is not ("dark" or "light"))
                throw new ArgumentException("Tema inválido. Use 'dark' ou 'light'.", nameof(theme));

            PreferredTheme = normalizedTheme;
        }

        if (!string.IsNullOrWhiteSpace(locale))
        {
            var normalizedLocale = locale.Trim();
            if (normalizedLocale is not ("en-US" or "pt-BR" or "es-419"))
                throw new ArgumentException("Localidade inválida. Use 'en-US', 'pt-BR' ou 'es-419'.", nameof(locale));

            PreferredLocale = normalizedLocale;
        }

        MarkAsUpdated();
    }

    public bool HasSufficientCredits(int amount) => amount >= 0 && CreditBalance >= amount;

    public CreditTransaction AddCredits(
        int amount,
        CreditTransactionType type,
        string reason,
        string? externalReference = null)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "A quantidade de créditos a adicionar deve ser maior que zero.");

        if (type == CreditTransactionType.Consumption)
            throw new ArgumentException("Use ConsumeCredits para débitos de créditos.", nameof(type));

        checked
        {
            CreditBalance += amount;
        }

        MarkAsUpdated();
        return new CreditTransaction(Id, type, amount, CreditBalance, reason, externalReference);
    }

    public CreditTransaction ConsumeCredits(
        int amount,
        string reason,
        string? externalReference = null)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "A quantidade de créditos a consumir deve ser maior que zero.");

        if (CreditBalance < amount)
            throw new InvalidOperationException($"Saldo de créditos insuficiente. Disponível: {CreditBalance}, necessário: {amount}.");

        CreditBalance -= amount;
        MarkAsUpdated();
        return new CreditTransaction(Id, CreditTransactionType.Consumption, -amount, CreditBalance, reason, externalReference);
    }

    public string[] GetScopesArray() =>
        AllowedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void UpdatePasswordHash(string newPasswordHash)
    {
        if (string.IsNullOrWhiteSpace(newPasswordHash))
            throw new ArgumentException("PasswordHash é obrigatório.", nameof(newPasswordHash));

        PasswordHash = newPasswordHash;
        MarkAsUpdated();
    }

    public void LinkSocialAccount(string provider, string socialEmail)
    {
        if (string.IsNullOrWhiteSpace(socialEmail))
            throw new ArgumentException("E-mail/identificador social é obrigatório.", nameof(socialEmail));

        var norm = socialEmail.Trim().ToLowerInvariant();
        switch (provider.Trim().ToLowerInvariant())
        {
            case "google":
                GoogleEmail = norm;
                break;
            case "facebook":
                FacebookEmail = norm;
                break;
            default:
                throw new ArgumentException("Provedor social inválido. Use 'google' ou 'facebook'.", nameof(provider));
        }

        MarkAsUpdated();
    }

    public void UnlinkSocialAccount(string provider)
    {
        switch (provider.Trim().ToLowerInvariant())
        {
            case "google":
                GoogleEmail = null;
                break;
            case "facebook":
                FacebookEmail = null;
                break;
            default:
                throw new ArgumentException("Provedor social inválido. Use 'google' ou 'facebook'.", nameof(provider));
        }

        MarkAsUpdated();
    }

    public void SetActive(bool isActive)
    {
        if (IsAdmin && !isActive)
            throw new InvalidOperationException("Não é permitido desativar o único usuário Administrador.");

        IsActive = isActive;
        MarkAsUpdated();
    }

    public void MarkAsMergedInto(Guid primaryUserId)
    {
        if (IsAdmin)
            throw new InvalidOperationException("Não é permitido encerrar uma conta Administradora via mesclagem.");

        if (primaryUserId == Guid.Empty || primaryUserId == Id)
            throw new ArgumentException("Conta principal inválida para mesclagem.", nameof(primaryUserId));

        GoogleEmail = null;
        FacebookEmail = null;
        IsActive = false;
        Username = $"merged_{Id:N}";
        Email = $"merged_{Id:N}@archived.local";
        MarkAsUpdated();
    }
}
