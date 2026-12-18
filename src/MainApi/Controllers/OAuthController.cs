using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Domain.Entities;
using Domain.Enums;
using Domain.Repositories;
using MainApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace MainApi.Controllers;

[ApiController]
[Route("api/v1/oauth")]
[Route("oauth")]
[Produces("application/json")]
public class OAuthController : ControllerBase
{
    private readonly IOAuthTokenService _tokenService;
    private readonly IUserAccountRepository? _userRepository;
    private readonly ICreditTransactionRepository? _creditTransactionRepository;
    private readonly OAuth2Options? _oauthOptions;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;
    private readonly IHttpClientFactory? _httpClientFactory;

    public OAuthController(
        IOAuthTokenService tokenService,
        IUserAccountRepository? userRepository = null,
        ICreditTransactionRepository? creditTransactionRepository = null,
        IOptions<OAuth2Options>? oauthOptions = null,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null,
        IHttpClientFactory? httpClientFactory = null)
    {
        _tokenService = tokenService;
        _userRepository = userRepository;
        _creditTransactionRepository = creditTransactionRepository;
        _oauthOptions = oauthOptions?.Value;
        _configuration = configuration;
        _environment = environment;
        _httpClientFactory = httpClientFactory;
    }

    public sealed record DirectLoginRequest(string Identifier, string Password);
    public sealed record DevSocialLoginRequest(string Provider, string Email, string? DisplayName = null);
    public sealed record SocialCallbackRequest(string Provider, string Code, string? RedirectUri = null);

    [HttpPost("token")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OAuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(OAuthErrorResponse), StatusCodes.Status401Unauthorized)]
    public ActionResult<OAuthTokenResponse> Token([FromBody] OAuthTokenRequest request)
    {
        var result = _tokenService.IssueToken(request);
        if (!result.Succeeded)
        {
            if (result.Error?.Error == "invalid_client")
                return Unauthorized(result.Error);

            return BadRequest(result.Error);
        }

        return Ok(result.Token);
    }

    // Login seguro para o Front-End (aceita username ou e-mail sem expor client_secret no navegador)
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OAuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<OAuthTokenResponse>> Login(
        [FromBody] DirectLoginRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Identifier) || string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(new { message = "Informe usuário/e-mail e senha." });

        var username = request.Identifier.Trim();
        if (username.Contains('@') && _userRepository is not null)
        {
            var byEmail = await _userRepository.GetByEmailAsync(username, cancellationToken);
            if (byEmail is not null)
                username = byEmail.Username;
        }

        var studioClient = _oauthOptions?.Clients.FirstOrDefault(c =>
            c.AllowedGrantTypes.Any(g => string.Equals(g, "password", StringComparison.OrdinalIgnoreCase)));

        if (studioClient is null || string.IsNullOrWhiteSpace(studioClient.ClientSecret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Cliente OAuth interno não configurado." });

        var result = _tokenService.IssueToken(new OAuthTokenRequest(
            GrantType: "password",
            ClientId: studioClient.ClientId,
            ClientSecret: studioClient.ClientSecret,
            Username: username,
            Password: request.Password));

        if (!result.Succeeded)
            return Unauthorized(new { message = result.Error?.ErrorDescription ?? "Usuário ou senha inválidos." });

        return Ok(result.Token);
    }

    // Provedores de login/cadastro social (Google e Facebook OAuth 2.0)
    [HttpGet("social/providers")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult SocialProviders()
    {
        var googleClientId = _configuration?["SocialAuth:GoogleClientId"];
        var googleClientSecret = _configuration?["SocialAuth:GoogleClientSecret"];
        var googleRedirect = _configuration?["SocialAuth:GoogleRedirectUri"] ?? "http://localhost:3000/auth/callback/google";
        var fbAppId = _configuration?["SocialAuth:FacebookAppId"];
        var fbAppSecret = _configuration?["SocialAuth:FacebookAppSecret"];
        var fbRedirect = _configuration?["SocialAuth:FacebookRedirectUri"] ?? "http://localhost:3000/auth/callback/facebook";

        var googleEnabled = !string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret);
        var fbEnabled = !string.IsNullOrWhiteSpace(fbAppId) && !string.IsNullOrWhiteSpace(fbAppSecret);

        var googleUrl = googleEnabled
            ? $"https://accounts.google.com/o/oauth2/v2/auth?client_id={Uri.EscapeDataString(googleClientId!)}&redirect_uri={Uri.EscapeDataString(googleRedirect)}&response_type=code&scope=openid%20email%20profile"
            : null;

        var fbScope = _configuration?["SocialAuth:FacebookScope"];
        if (string.IsNullOrWhiteSpace(fbScope))
            fbScope = "public_profile";

        var fbUrl = fbEnabled
            ? $"https://www.facebook.com/v20.0/dialog/oauth?client_id={Uri.EscapeDataString(fbAppId!)}&redirect_uri={Uri.EscapeDataString(fbRedirect)}&scope={Uri.EscapeDataString(fbScope)}"
            : null;

        var isDev = _environment?.IsDevelopment() == true;

        return Ok(new
        {
            devMode = isDev,
            google = new { enabled = googleEnabled || isDev, liveOAuth = googleEnabled, authorizeUrl = googleUrl },
            facebook = new { enabled = fbEnabled || isDev, liveOAuth = fbEnabled, authorizeUrl = fbUrl }
        });
    }

    // Login/Cadastro Social local para testes em ambiente Development (bloqueado em Production)
    [HttpPost("social/dev-login")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OAuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OAuthTokenResponse>> DevSocialLogin(
        [FromBody] DevSocialLoginRequest request,
        CancellationToken cancellationToken)
    {
        if (_environment?.IsDevelopment() != true)
            return NotFound();

        if (_userRepository is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Repositório de usuários indisponível." });

        var provider = request.Provider?.Trim().ToLowerInvariant();
        if (provider is not ("google" or "facebook"))
            return BadRequest(new { message = "Provedor inválido. Use 'google' ou 'facebook'." });

        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
            return BadRequest(new { message = "Informe um e-mail válido para o login social." });

        return await IssueSocialUserTokenAsync(provider, request.Email, request.DisplayName, cancellationToken);
    }

    // Troca oficial de Authorization Code OAuth 2.0 (Facebook & Google) -> JWT da plataforma
    [HttpPost("social/callback")]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OAuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<OAuthTokenResponse>> SocialCallback(
        [FromBody] SocialCallbackRequest request,
        CancellationToken cancellationToken)
    {
        if (_userRepository is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Repositório de usuários indisponível." });

        var provider = request.Provider?.Trim().ToLowerInvariant();
        if (provider is not ("google" or "facebook"))
            return BadRequest(new { message = "Provedor inválido. Use 'google' ou 'facebook'." });

        if (string.IsNullOrWhiteSpace(request.Code))
            return BadRequest(new { message = "Código de autorização OAuth (code) não informado." });

        var (email, displayName, errorResult) = await ExchangeSocialCodeAsync(provider, request.Code, request.RedirectUri, cancellationToken);
        if (errorResult is not null)
            return errorResult;

        return await IssueSocialUserTokenAsync(provider, email!, displayName, cancellationToken);
    }

    // Vincular conta Google ou Facebook ao MESMO usuário autenticado (OAuth 2.0 real)
    [HttpPost("social/link")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> LinkSocialAccount(
        [FromBody] SocialCallbackRequest request,
        CancellationToken cancellationToken)
    {
        if (_userRepository is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Repositório de usuários indisponível." });

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return Unauthorized(new { message = "Usuário não autenticado." });

        var currentUser = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (currentUser is null)
            return NotFound(new { message = "Usuário não encontrado." });

        var provider = request.Provider?.Trim().ToLowerInvariant();
        if (provider is not ("google" or "facebook"))
            return BadRequest(new { message = "Provedor inválido. Use 'google' ou 'facebook'." });

        if (string.IsNullOrWhiteSpace(request.Code))
            return BadRequest(new { message = "Código OAuth (code) obrigatório." });

        var (email, _, errorResult) = await ExchangeSocialCodeAsync(provider, request.Code, request.RedirectUri, cancellationToken);
        if (errorResult is not null)
            return errorResult;

        currentUser.LinkSocialAccount(provider, email!);
        await _userRepository.UpdateAsync(currentUser, cancellationToken);

        return Ok(new
        {
            message = $"Conta {provider.ToUpperInvariant()} ({email}) vinculada com sucesso ao seu perfil!",
            provider,
            linkedEmail = email,
            googleConnected = !string.IsNullOrWhiteSpace(currentUser.GoogleEmail),
            googleEmail = currentUser.GoogleEmail,
            facebookConnected = !string.IsNullOrWhiteSpace(currentUser.FacebookEmail),
            facebookEmail = currentUser.FacebookEmail
        });
    }

    // Vínculo social em modo Development (para testes locais quando um provedor ainda não está em live OAuth)
    [HttpPost("social/dev-link")]
    [Authorize]
    [Consumes("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> DevLinkSocialAccount(
        [FromBody] DevSocialLoginRequest request,
        CancellationToken cancellationToken)
    {
        if (_environment?.IsDevelopment() != true)
            return NotFound();

        if (_userRepository is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var username = User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(username))
            return Unauthorized();

        var currentUser = await _userRepository.GetByUsernameAsync(username, cancellationToken);
        if (currentUser is null)
            return NotFound();

        var provider = request.Provider?.Trim().ToLowerInvariant();
        if (provider is not ("google" or "facebook"))
            return BadRequest(new { message = "Provedor inválido. Use 'google' ou 'facebook'." });

        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
            return BadRequest(new { message = "Informe um e-mail válido." });

        currentUser.LinkSocialAccount(provider, request.Email.Trim().ToLowerInvariant());
        await _userRepository.UpdateAsync(currentUser, cancellationToken);

        return Ok(new
        {
            message = $"Conta {provider.ToUpperInvariant()} vinculada ao seu perfil!",
            provider,
            linkedEmail = request.Email.Trim().ToLowerInvariant(),
            googleConnected = !string.IsNullOrWhiteSpace(currentUser.GoogleEmail),
            googleEmail = currentUser.GoogleEmail,
            facebookConnected = !string.IsNullOrWhiteSpace(currentUser.FacebookEmail),
            facebookEmail = currentUser.FacebookEmail
        });
    }

    private async Task<(string? Email, string? DisplayName, ActionResult? Error)> ExchangeSocialCodeAsync(
        string provider,
        string code,
        string? customRedirectUri,
        CancellationToken cancellationToken)
    {
        var httpClient = _httpClientFactory?.CreateClient() ?? new HttpClient();
        string? email = null;
        string? displayName = null;

        if (provider == "facebook")
        {
            var appId = _configuration?["SocialAuth:FacebookAppId"];
            var appSecret = _configuration?["SocialAuth:FacebookAppSecret"];
            var configuredRedirect = _configuration?["SocialAuth:FacebookRedirectUri"] ?? "http://localhost:3000/auth/callback/facebook";
            var redirectUri = string.IsNullOrWhiteSpace(customRedirectUri) ? configuredRedirect : customRedirectUri.Trim();

            if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret))
                return (null, null, StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Facebook OAuth não configurado no servidor." }));

            var tokenUrl =
                $"https://graph.facebook.com/v20.0/oauth/access_token" +
                $"?client_id={Uri.EscapeDataString(appId)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&client_secret={Uri.EscapeDataString(appSecret)}" +
                $"&code={Uri.EscapeDataString(code.Trim())}";

            using var tokenResp = await httpClient.GetAsync(tokenUrl, cancellationToken);
            var tokenBody = await tokenResp.Content.ReadAsStringAsync(cancellationToken);
            if (!tokenResp.IsSuccessStatusCode)
                return (null, null, Unauthorized(new { message = $"Facebook rejeitou o código de autenticação: {tokenBody}" }));

            using var tokenDoc = JsonDocument.Parse(tokenBody);
            var fbAccessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var atEl) ? atEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(fbAccessToken))
                return (null, null, Unauthorized(new { message = "Token de acesso do Facebook ausente na resposta." }));

            var meUrl = $"https://graph.facebook.com/v20.0/me?fields=id,name,email&access_token={Uri.EscapeDataString(fbAccessToken)}";
            using var meResp = await httpClient.GetAsync(meUrl, cancellationToken);
            var meBody = await meResp.Content.ReadAsStringAsync(cancellationToken);
            if (!meResp.IsSuccessStatusCode)
                return (null, null, Unauthorized(new { message = $"Falha ao ler perfil do Facebook: {meBody}" }));

            using var meDoc = JsonDocument.Parse(meBody);
            var fbId = meDoc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            displayName = meDoc.RootElement.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            email = meDoc.RootElement.TryGetProperty("email", out var emailEl) ? emailEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(email))
            {
                if (string.IsNullOrWhiteSpace(fbId))
                    return (null, null, Unauthorized(new { message = "Não foi possível identificar sua conta do Facebook." }));
                email = $"fb_{fbId}@facebook.myimgtools.local";
            }
        }
        else
        {
            var clientId = _configuration?["SocialAuth:GoogleClientId"];
            var clientSecret = _configuration?["SocialAuth:GoogleClientSecret"];
            var configuredRedirect = _configuration?["SocialAuth:GoogleRedirectUri"] ?? "http://localhost:3000/auth/callback/google";
            var redirectUri = string.IsNullOrWhiteSpace(customRedirectUri) ? configuredRedirect : customRedirectUri.Trim();

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                return (null, null, StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Google OAuth não configurado no servidor." }));

            using var formContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code.Trim(),
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["redirect_uri"] = redirectUri,
                ["grant_type"] = "authorization_code"
            });

            using var tokenResp = await httpClient.PostAsync("https://oauth2.googleapis.com/token", formContent, cancellationToken);
            var tokenBody = await tokenResp.Content.ReadAsStringAsync(cancellationToken);
            if (!tokenResp.IsSuccessStatusCode)
                return (null, null, Unauthorized(new { message = $"Google rejeitou o código de autenticação: {tokenBody}" }));

            using var tokenDoc = JsonDocument.Parse(tokenBody);
            var gAccessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var atEl) ? atEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(gAccessToken))
                return (null, null, Unauthorized(new { message = "Token de acesso do Google ausente na resposta." }));

            using var infoReq = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
            infoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gAccessToken);
            using var infoResp = await httpClient.SendAsync(infoReq, cancellationToken);
            var infoBody = await infoResp.Content.ReadAsStringAsync(cancellationToken);
            if (!infoResp.IsSuccessStatusCode)
                return (null, null, Unauthorized(new { message = $"Falha ao ler perfil do Google: {infoBody}" }));

            using var infoDoc = JsonDocument.Parse(infoBody);
            email = infoDoc.RootElement.TryGetProperty("email", out var emailEl) ? emailEl.GetString() : null;
            displayName = infoDoc.RootElement.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(email))
                return (null, null, Unauthorized(new { message = "O Google não retornou o endereço de e-mail da conta." }));
        }

        return (email, displayName, null);
    }

    private async Task<ActionResult<OAuthTokenResponse>> IssueSocialUserTokenAsync(
        string provider,
        string email,
        string? displayName,
        CancellationToken cancellationToken)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();
        var user = await _userRepository!.GetBySocialEmailAsync(provider, normalizedEmail, cancellationToken)
            ?? await _userRepository.GetByEmailAsync(normalizedEmail, cancellationToken);

        // Segredo criptográfico efêmero (256 bits) — nunca previsível nem reutilizado
        var ephemeralPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        if (user is null)
        {
            var baseName = !string.IsNullOrWhiteSpace(displayName)
                ? displayName.Trim()
                : normalizedEmail.Split('@')[0];

            var cleanUsername = new string(baseName
                .ToLowerInvariant()
                .Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-')
                .ToArray());

            if (cleanUsername.Length < 3)
                cleanUsername = $"{provider}_user";

            if (await _userRepository.GetByUsernameAsync(cleanUsername, cancellationToken) is not null)
                cleanUsername = $"{cleanUsername}_{Random.Shared.Next(100, 999)}";

            var permanentRandomPassword = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var scopes = string.Join(' ', OAuth2Scopes.StandardUserScopes);
            user = new UserAccount(
                username: cleanUsername,
                email: normalizedEmail,
                passwordHash: PasswordHasher.Hash(permanentRandomPassword),
                isAdmin: false,
                allowedScopes: scopes,
                adminKeyHash: null,
                planTier: UserPlanTier.Free);

            user.LinkSocialAccount(provider, normalizedEmail);
            await _userRepository.AddAsync(user, cancellationToken);

            if (_creditTransactionRepository is not null && user.CreditBalance > 0)
            {
                var tx = new CreditTransaction(
                    user.Id,
                    CreditTransactionType.InitialGrant,
                    user.CreditBalance,
                    user.CreditBalance,
                    $"Créditos iniciais ({provider.ToUpperInvariant()} Login)");
                await _creditTransactionRepository.AddAsync(tx, cancellationToken);
            }
        }
        else
        {
            if (!user.IsActive)
                return Unauthorized(new { message = "Conta desativada." });

            // Rotaciona automaticamente qualquer hash sintético legado previsível para 256 bits aleatórios
            var legacyPredictable = $"SocialOAuth!{provider}_{normalizedEmail}";
            var rotated = false;
            if (PasswordHasher.Verify(legacyPredictable, user.PasswordHash))
            {
                var secureRandom = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                user.UpdatePasswordHash(PasswordHasher.Hash(secureRandom));
                rotated = true;
            }

            if ((provider == "google" && string.IsNullOrWhiteSpace(user.GoogleEmail)) ||
                (provider == "facebook" && string.IsNullOrWhiteSpace(user.FacebookEmail)))
            {
                user.LinkSocialAccount(provider, normalizedEmail);
                rotated = true;
            }

            if (rotated)
                await _userRepository.UpdateAsync(user, cancellationToken);
        }

        var studioClient = _oauthOptions?.Clients.FirstOrDefault(c =>
            c.AllowedGrantTypes.Any(g => string.Equals(g, "password", StringComparison.OrdinalIgnoreCase)));

        if (studioClient is null || string.IsNullOrWhiteSpace(studioClient.ClientSecret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Cliente OAuth interno não configurado." });

        var originalHash = user.PasswordHash;
        OAuthTokenResult result;
        user.UpdatePasswordHash(PasswordHasher.Hash(ephemeralPassword));
        await _userRepository.UpdateAsync(user, cancellationToken);
        try
        {
            result = _tokenService.IssueToken(new OAuthTokenRequest(
                GrantType: "password",
                ClientId: studioClient.ClientId,
                ClientSecret: studioClient.ClientSecret,
                Username: user.Username,
                Password: ephemeralPassword));
        }
        finally
        {
            user.UpdatePasswordHash(originalHash);
            await _userRepository.UpdateAsync(user, cancellationToken);
        }

        if (!result.Succeeded)
            return Unauthorized(new { message = result.Error?.ErrorDescription ?? "Falha ao autenticar via provedor social." });

        return Ok(result.Token);
    }

    [HttpGet("userinfo")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public IActionResult UserInfo()
    {
        var scopes = User.FindAll("scp")
            .Concat(User.FindAll("http://schemas.microsoft.com/identity/claims/scope"))
            .Select(c => c.Value)
            .Concat(User.FindAll("scope").SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Ok(new
        {
            sub = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"),
            client_id = User.FindFirstValue("client_id"),
            username = User.FindFirstValue(ClaimTypes.Name),
            email = User.FindFirstValue(ClaimTypes.Email),
            role = User.FindFirstValue(ClaimTypes.Role),
            plan = User.FindFirstValue("plan") ?? "Free",
            scopes
        });
    }

    [HttpGet("scopes")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Scopes()
    {
        return Ok(new
        {
            grant_types_supported = new[] { "client_credentials", "password", "refresh_token" },
            token_endpoint = "/api/v1/oauth/token",
            userinfo_endpoint = "/api/v1/oauth/userinfo",
            scopes_supported = OAuth2Scopes.All
        });
    }
}
