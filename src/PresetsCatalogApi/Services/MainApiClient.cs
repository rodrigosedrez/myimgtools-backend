using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aplication.DTOs.PlatformPresets;
using Microsoft.Extensions.Options;
using PresetsCatalogApi.Models;

namespace PresetsCatalogApi.Services;

public interface IMainApiClient
{
    Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsByPortalAsync(string portalName, CancellationToken cancellationToken = default);
    Task<PlatformPresetResponse> CreateSystemPresetAsync(CreatePlatformPresetRequest request, CancellationToken cancellationToken = default);
}

public sealed class MainApiClient : IMainApiClient
{
    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _httpClient;
    private readonly AiCollectorOptions _options;
    private string? _cachedToken;
    private DateTime _tokenExpiresAtUtc = DateTime.MinValue;

    public MainApiClient(HttpClient httpClient, IOptions<AiCollectorOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _httpClient.BaseAddress = new Uri(_options.MainApiBaseUrl.TrimEnd('/') + "/");
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsAsync(CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/platform-presets");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var items = await response.Content.ReadFromJsonAsync<List<PlatformPresetResponse>>(JsonOptions, cancellationToken);
        return items ?? [];
    }

    public async Task<IReadOnlyList<PlatformPresetResponse>> GetPresetsByPortalAsync(
        string portalName,
        CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var encoded = Uri.EscapeDataString(portalName.Trim());
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/platform-presets/portal/{encoded}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var items = await response.Content.ReadFromJsonAsync<List<PlatformPresetResponse>>(JsonOptions, cancellationToken);
        return items ?? [];
    }

    public async Task<PlatformPresetResponse> CreateSystemPresetAsync(
        CreatePlatformPresetRequest payload,
        CancellationToken cancellationToken = default)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/platform-presets")
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var created = await response.Content.ReadFromJsonAsync<PlatformPresetResponse>(JsonOptions, cancellationToken);
        return created ?? throw new InvalidOperationException("Resposta vazia ao criar preset na MainApi.");
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedToken) && DateTime.UtcNow < _tokenExpiresAtUtc)
            return _cachedToken;

        var tokenPayload = new
        {
            grant_type = "client_credentials",
            client_id = _options.OAuthClientId,
            client_secret = _options.OAuthClientSecret,
            scope = _options.OAuthScope
        };

        using var response = await _httpClient.PostAsJsonAsync("oauth/token", tokenPayload, cancellationToken);
        response.EnsureSuccessStatusCode();

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Não foi possível obter o token OAuth 2.0 na MainApi.");

        _cachedToken = token.AccessToken;
        _tokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(30, token.ExpiresIn - 60));
        return _cachedToken;
    }
}
