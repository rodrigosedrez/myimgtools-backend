namespace MainApi.Security;

public sealed class OAuth2Options
{
    public const string SectionName = "OAuth2";

    public string Issuer { get; set; } = "MyImgTools.Auth";
    public string Audience { get; set; } = "MyImgTools.Api";
    public string SecretKey { get; set; } = string.Empty;
    public string AdminApiKey { get; set; } = string.Empty;
    public int AccessTokenExpirationMinutes { get; set; } = 60;
    public int RefreshTokenExpirationMinutes { get; set; } = 1440;
    public List<OAuth2ClientConfig> Clients { get; set; } = [];
    public List<OAuth2UserConfig> Users { get; set; } = [];
}

public sealed class OAuth2ClientConfig
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public Guid ServiceOwnerId { get; set; }
    public List<string> AllowedGrantTypes { get; set; } = [];
    public List<string> AllowedScopes { get; set; } = [];
}

public sealed class OAuth2UserConfig
{
    public Guid UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = "User";
    public List<string> AllowedScopes { get; set; } = [];
}
