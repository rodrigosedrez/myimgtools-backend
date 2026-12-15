using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Domain.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace MainApi.Security;

public interface IOAuthTokenService
{
    OAuthTokenResult IssueToken(OAuthTokenRequest request);
}

public sealed class OAuthTokenService : IOAuthTokenService
{
    private sealed record RefreshTokenEntry(
        Guid OwnerId,
        string ClientId,
        string? Username,
        string? Email,
        string Role,
        string PlanTier,
        string[] Scopes,
        DateTime ExpiresAtUtc);

    private readonly OAuth2Options _options;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ConcurrentDictionary<string, RefreshTokenEntry> _refreshTokens = new();

    public OAuthTokenService(IOptions<OAuth2Options> options, IServiceScopeFactory? scopeFactory = null)
    {
        _options = options.Value;
        _scopeFactory = scopeFactory;
    }

    public OAuthTokenResult IssueToken(OAuthTokenRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.GrantType))
            return OAuthTokenResult.Failure("invalid_request", "O campo 'grant_type' é obrigatório.");

        if (string.IsNullOrWhiteSpace(request.ClientId))
            return OAuthTokenResult.Failure("invalid_client", "O campo 'client_id' é obrigatório.");

        var client = _options.Clients.FirstOrDefault(c =>
            string.Equals(c.ClientId, request.ClientId, StringComparison.Ordinal));

        if (client is null || !string.Equals(client.ClientSecret, request.ClientSecret, StringComparison.Ordinal))
            return OAuthTokenResult.Failure("invalid_client", "Credenciais do cliente OAuth 2.0 inválidas.");

        var grantType = request.GrantType.Trim().ToLowerInvariant();
        if (!client.AllowedGrantTypes.Any(g => string.Equals(g, grantType, StringComparison.OrdinalIgnoreCase)))
            return OAuthTokenResult.Failure("unauthorized_client", $"O grant_type '{grantType}' não é permitido para este cliente.");

        return grantType switch
        {
            "client_credentials" => HandleClientCredentials(client, request.Scope),
            "password" => HandlePasswordGrant(client, request),
            "refresh_token" => HandleRefreshTokenGrant(client, request),
            _ => OAuthTokenResult.Failure("unsupported_grant_type", $"Grant type '{grantType}' não suportado.")
        };
    }

    private OAuthTokenResult HandleClientCredentials(OAuth2ClientConfig client, string? requestedScope)
    {
        var scopes = ResolveScopes(requestedScope, client.AllowedScopes);
        if (scopes is null)
            return OAuthTokenResult.Failure("invalid_scope", "Um ou mais escopos solicitados não são permitidos.");

        var token = GenerateJwt(
            ownerId: client.ServiceOwnerId,
            clientId: client.ClientId,
            username: null,
            email: null,
            role: "ServiceClient",
            planTier: "Paid",
            scopes: scopes,
            includeRefreshToken: false);

        return OAuthTokenResult.Success(token);
    }

    private OAuthTokenResult HandlePasswordGrant(OAuth2ClientConfig client, OAuthTokenRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
            return OAuthTokenResult.Failure("invalid_request", "Os campos 'username' e 'password' são obrigatórios.");

        Guid userId;
        string username;
        string email;
        string role;
        string planTier;
        IReadOnlyCollection<string> userAllowedScopes;

        if (_scopeFactory is not null)
        {
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetService<IUserAccountRepository>();
            var dbUser = repo?.GetByUsernameAsync(request.Username).GetAwaiter().GetResult();

            if (dbUser is null || !dbUser.IsActive || !PasswordHasher.Verify(request.Password, dbUser.PasswordHash))
                return OAuthTokenResult.Failure("invalid_grant", "Usuário ou senha inválidos.");

            userId = dbUser.Id;
            username = dbUser.Username;
            email = dbUser.Email;
            role = dbUser.Role;
            planTier = dbUser.PlanTier.ToString();
            userAllowedScopes = dbUser.GetScopesArray();
        }
        else
        {
            var user = _options.Users.FirstOrDefault(u =>
                string.Equals(u.Username, request.Username, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(u.Password, request.Password, StringComparison.Ordinal));

            if (user is null)
                return OAuthTokenResult.Failure("invalid_grant", "Usuário ou senha inválidos.");

            userId = user.UserId;
            username = user.Username;
            email = user.Email;
            role = user.Role;
            planTier = string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase) ? "Paid" : "Free";
            userAllowedScopes = user.AllowedScopes;
        }

        var effectiveAllowedScopes = client.AllowedScopes
            .Intersect(userAllowedScopes, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var scopes = ResolveScopes(request.Scope, effectiveAllowedScopes);
        if (scopes is null)
            return OAuthTokenResult.Failure("invalid_scope", "Um ou mais escopos solicitados não são permitidos para este usuário.");

        var token = GenerateJwt(
            ownerId: userId,
            clientId: client.ClientId,
            username: username,
            email: email,
            role: role,
            planTier: planTier,
            scopes: scopes,
            includeRefreshToken: true);

        return OAuthTokenResult.Success(token);
    }

    private OAuthTokenResult HandleRefreshTokenGrant(OAuth2ClientConfig client, OAuthTokenRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            return OAuthTokenResult.Failure("invalid_request", "O campo 'refresh_token' é obrigatório.");

        if (!_refreshTokens.TryRemove(request.RefreshToken, out var entry))
            return OAuthTokenResult.Failure("invalid_grant", "Refresh token inválido ou já utilizado.");

        if (!string.Equals(entry.ClientId, client.ClientId, StringComparison.Ordinal) || entry.ExpiresAtUtc <= DateTime.UtcNow)
            return OAuthTokenResult.Failure("invalid_grant", "Refresh token expirado ou não pertence a este cliente.");

        var token = GenerateJwt(
            ownerId: entry.OwnerId,
            clientId: entry.ClientId,
            username: entry.Username,
            email: entry.Email,
            role: entry.Role,
            planTier: entry.PlanTier,
            scopes: entry.Scopes,
            includeRefreshToken: true);

        return OAuthTokenResult.Success(token);
    }

    private static string[]? ResolveScopes(string? requestedScope, IReadOnlyCollection<string> allowedScopes)
    {
        if (string.IsNullOrWhiteSpace(requestedScope))
            return allowedScopes.ToArray();

        var requested = requestedScope
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var allowedSet = new HashSet<string>(allowedScopes, StringComparer.OrdinalIgnoreCase);
        if (requested.Any(s => !allowedSet.Contains(s)))
            return null;

        return requested;
    }

    private OAuthTokenResponse GenerateJwt(
        Guid ownerId,
        string clientId,
        string? username,
        string? email,
        string role,
        string planTier,
        string[] scopes,
        bool includeRefreshToken)
    {
        var now = DateTime.UtcNow;
        var expiresAt = now.AddMinutes(_options.AccessTokenExpirationMinutes);
        var scopeString = string.Join(' ', scopes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, ownerId.ToString()),
            new(ClaimTypes.NameIdentifier, ownerId.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new("client_id", clientId),
            new("scope", scopeString),
            new(ClaimTypes.Role, role),
            new("plan", planTier)
        };

        if (!string.IsNullOrWhiteSpace(username))
            claims.Add(new Claim(ClaimTypes.Name, username));

        if (!string.IsNullOrWhiteSpace(email))
            claims.Add(new Claim(ClaimTypes.Email, email));

        foreach (var scope in scopes)
        {
            claims.Add(new Claim("scp", scope));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SecretKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var jwt = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now,
            expires: expiresAt,
            signingCredentials: credentials);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(jwt);

        string? refreshToken = null;
        if (includeRefreshToken)
        {
            refreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
            _refreshTokens[refreshToken] = new RefreshTokenEntry(
                ownerId,
                clientId,
                username,
                email,
                role,
                planTier,
                scopes,
                now.AddMinutes(_options.RefreshTokenExpirationMinutes));
        }

        return new OAuthTokenResponse(
            AccessToken: accessToken,
            TokenType: "Bearer",
            ExpiresIn: _options.AccessTokenExpirationMinutes * 60,
            Scope: scopeString,
            RefreshToken: refreshToken);
    }
}
