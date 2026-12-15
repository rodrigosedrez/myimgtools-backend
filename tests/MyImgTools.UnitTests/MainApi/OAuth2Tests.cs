using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using MainApi.Controllers;
using MainApi.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MyImgTools.UnitTests.MainApi;

public class OAuth2Tests
{
    private static OAuthTokenService CreateTokenService()
    {
        var options = Options.Create(new OAuth2Options
        {
            Issuer = "MyImgTools.Test",
            Audience = "MyImgTools.Api",
            SecretKey = "SUPER_SECRET_TEST_KEY_WITH_MORE_THAN_32_CHARS!",
            AccessTokenExpirationMinutes = 30,
            RefreshTokenExpirationMinutes = 120,
            Clients =
            [
                new OAuth2ClientConfig
                {
                    ClientId = "studio-client",
                    ClientSecret = "studio-secret",
                    ServiceOwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    AllowedGrantTypes = ["password", "client_credentials", "refresh_token"],
                    AllowedScopes = [.. OAuth2Scopes.All]
                }
            ],
            Users =
            [
                new OAuth2UserConfig
                {
                    UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                    Username = "admin",
                    Password = "Admin@123",
                    Email = "admin@test.local",
                    Role = "Admin",
                    AllowedScopes = [OAuth2Scopes.MediaRead, OAuth2Scopes.MediaWrite]
                }
            ]
        });

        return new OAuthTokenService(options);
    }

    [Fact]
    public void ClientCredentialsGrant_WithValidCredentials_ShouldIssueJwtWithoutRefreshToken()
    {
        var service = CreateTokenService();

        var result = service.IssueToken(new OAuthTokenRequest(
            GrantType: "client_credentials",
            ClientId: "studio-client",
            ClientSecret: "studio-secret",
            Scope: "media.read jobs.write"));

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Token);
        Assert.Equal("Bearer", result.Token.TokenType);
        Assert.Null(result.Token.RefreshToken);
        Assert.Equal("media.read jobs.write", result.Token.Scope);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(result.Token.AccessToken);
        Assert.Equal("11111111-1111-1111-1111-111111111111", jwt.Subject);
        Assert.Contains(jwt.Claims, c => c.Type == "scp" && c.Value == "media.read");
        Assert.Contains(jwt.Claims, c => c.Type == "scp" && c.Value == "jobs.write");
    }

    [Fact]
    public void PasswordAndRefreshTokenGrants_ShouldRotateRefreshToken()
    {
        var service = CreateTokenService();

        var loginResult = service.IssueToken(new OAuthTokenRequest(
            GrantType: "password",
            ClientId: "studio-client",
            ClientSecret: "studio-secret",
            Username: "admin",
            Password: "Admin@123"));

        Assert.True(loginResult.Succeeded);
        Assert.NotNull(loginResult.Token?.RefreshToken);

        var oldRefreshToken = loginResult.Token!.RefreshToken!;

        var refreshed = service.IssueToken(new OAuthTokenRequest(
            GrantType: "refresh_token",
            ClientId: "studio-client",
            ClientSecret: "studio-secret",
            RefreshToken: oldRefreshToken));

        Assert.True(refreshed.Succeeded);
        Assert.NotNull(refreshed.Token?.RefreshToken);
        Assert.NotEqual(oldRefreshToken, refreshed.Token!.RefreshToken);

        // Old refresh token cannot be reused
        var replay = service.IssueToken(new OAuthTokenRequest(
            GrantType: "refresh_token",
            ClientId: "studio-client",
            ClientSecret: "studio-secret",
            RefreshToken: oldRefreshToken));

        Assert.False(replay.Succeeded);
        Assert.Equal("invalid_grant", replay.Error?.Error);
    }

    [Fact]
    public void PasswordGrant_WithUnauthorizedScope_ShouldFailWithInvalidScope()
    {
        var service = CreateTokenService();

        var result = service.IssueToken(new OAuthTokenRequest(
            GrantType: "password",
            ClientId: "studio-client",
            ClientSecret: "studio-secret",
            Username: "admin",
            Password: "Admin@123",
            Scope: "presets.write"));

        Assert.False(result.Succeeded);
        Assert.Equal("invalid_scope", result.Error?.Error);
    }

    [Fact]
    public void OAuthController_InvalidClient_ShouldReturn401Unauthorized()
    {
        var controller = new OAuthController(CreateTokenService());

        var result = controller.Token(new OAuthTokenRequest(
            GrantType: "client_credentials",
            ClientId: "studio-client",
            ClientSecret: "wrong-secret"));

        Assert.IsType<UnauthorizedObjectResult>(result.Result);
    }

    [Fact]
    public void OAuthController_UserInfo_ShouldReturnClaimsAndScopes()
    {
        var controller = new OAuthController(CreateTokenService());
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            new Claim("client_id", "studio-client"),
            new Claim(ClaimTypes.Name, "admin"),
            new Claim("scp", OAuth2Scopes.MediaRead)
        };

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "JwtBearer"))
            }
        };

        var result = controller.UserInfo();
        Assert.IsType<OkObjectResult>(result);
    }
}
