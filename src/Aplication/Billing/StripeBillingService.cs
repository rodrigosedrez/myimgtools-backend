using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Domain.Enums;
using Microsoft.Extensions.Options;

namespace Aplication.Billing;

public sealed record StripeCheckoutSessionResult(
    bool Succeeded,
    string? SessionId,
    string? CheckoutUrl,
    string? ErrorMessage);

public interface IStripeBillingService
{
    bool IsConfigured { get; }
    bool IsWebhookConfigured { get; }
    Task<StripeCheckoutSessionResult> CreateCheckoutSessionAsync(
        Guid userId,
        string userEmail,
        BillingOfferDto offer,
        string? customSuccessUrl = null,
        string? customCancelUrl = null,
        CancellationToken cancellationToken = default);
    Task<JsonDocument?> RetrieveCheckoutSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default);
    bool VerifyWebhookSignature(string payload, string? stripeSignatureHeader, DateTimeOffset? utcNow = null);
}

public sealed class StripeBillingService : IStripeBillingService
{
    private readonly HttpClient _httpClient;
    private readonly StripeOptions _options;

    public StripeBillingService(HttpClient httpClient, IOptions<StripeOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public bool IsConfigured => _options.IsConfigured;
    public bool IsWebhookConfigured => _options.IsWebhookConfigured;

    public async Task<StripeCheckoutSessionResult> CreateCheckoutSessionAsync(
        Guid userId,
        string userEmail,
        BillingOfferDto offer,
        string? customSuccessUrl = null,
        string? customCancelUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsConfigured)
        {
            return new StripeCheckoutSessionResult(
                Succeeded: false,
                SessionId: null,
                CheckoutUrl: null,
                ErrorMessage: "Erro de conexão com o serviço de pagamento. Tente novamente em instantes.");
        }

        var mode = offer.OfferType == BillingOfferType.Subscription ? "subscription" : "payment";
        var successUrl = string.IsNullOrWhiteSpace(customSuccessUrl) ? _options.SuccessUrl : customSuccessUrl.Trim();
        var cancelUrl = string.IsNullOrWhiteSpace(customCancelUrl) ? _options.CancelUrl : customCancelUrl.Trim();

        var formFields = BuildCheckoutFormFields(userId, userEmail, offer, mode, successUrl, cancelUrl);

        var endpoint = $"{_options.ApiBaseUrl.TrimEnd('/')}/v1/checkout/sessions";
        var (ok, body) = await PostStripeCheckoutAsync(endpoint, formFields, cancellationToken);

        // Fallback automático: se algum método secundário (ex.: Pix) não estiver habilitado na conta Stripe,
        // tenta novamente usando apenas os métodos padrão configurados no Dashboard Stripe.
        if (!ok && offer.SupportedPaymentMethods.Length > 0)
        {
            var defaultMethodsOffer = offer with { SupportedPaymentMethods = [] };
            var fallbackFields = BuildCheckoutFormFields(userId, userEmail, defaultMethodsOffer, mode, successUrl, cancelUrl);
            (ok, body) = await PostStripeCheckoutAsync(endpoint, fallbackFields, cancellationToken);
        }

        if (!ok)
        {
            return new StripeCheckoutSessionResult(false, null, null, "Erro de conexão com o serviço de pagamento. Tente novamente em instantes.");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var sessionId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var checkoutUrl = doc.RootElement.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;

            return new StripeCheckoutSessionResult(true, sessionId, checkoutUrl, null);
        }
        catch (JsonException)
        {
            return new StripeCheckoutSessionResult(false, null, null, "Erro de conexão com o serviço de pagamento. Tente novamente em instantes.");
        }
    }

    public async Task<JsonDocument?> RetrieveCheckoutSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IsConfigured || string.IsNullOrWhiteSpace(sessionId))
            return null;

        var safeId = Uri.EscapeDataString(sessionId.Trim());
        var endpoint = $"{_options.ApiBaseUrl.TrimEnd('/')}/v1/checkout/sessions/{safeId}";
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.SecretKey);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<(bool Ok, string Body)> PostStripeCheckoutAsync(
        string endpoint,
        List<KeyValuePair<string, string>> formFields,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(formFields)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.SecretKey);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.IsSuccessStatusCode, body);
    }

    public static List<KeyValuePair<string, string>> BuildCheckoutFormFields(
        Guid userId,
        string userEmail,
        BillingOfferDto offer,
        string mode,
        string successUrl,
        string cancelUrl)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("mode", mode),
            new("success_url", successUrl),
            new("cancel_url", cancelUrl),
            new("client_reference_id", userId.ToString()),
            new("customer_email", userEmail),
            new("allow_promotion_codes", "true"),
            new("line_items[0][quantity]", "1"),
            new("line_items[0][price_data][currency]", offer.Currency.ToLowerInvariant()),
            new("line_items[0][price_data][unit_amount]", offer.UnitAmountCents.ToString(CultureInfo.InvariantCulture)),
            new("line_items[0][price_data][product_data][name]", offer.Name),
            new("line_items[0][price_data][product_data][description]", offer.Description),
            new("metadata[user_id]", userId.ToString()),
            new("metadata[offer_code]", offer.Code),
            new("metadata[offer_type]", offer.OfferType.ToString()),
            new("metadata[region]", offer.Region.ToString()),
            new("metadata[credits]", offer.CreditsGranted.ToString(CultureInfo.InvariantCulture))
        };

        if (offer.OfferType == BillingOfferType.Subscription)
        {
            fields.Add(new("line_items[0][price_data][recurring][interval]", offer.BillingInterval ?? "month"));
            fields.Add(new("subscription_data[metadata][user_id]", userId.ToString()));
            fields.Add(new("subscription_data[metadata][offer_code]", offer.Code));
            fields.Add(new("subscription_data[metadata][region]", offer.Region.ToString()));
            fields.Add(new("subscription_data[metadata][credits]", offer.CreditsGranted.ToString(CultureInfo.InvariantCulture)));
        }

        for (var i = 0; i < offer.SupportedPaymentMethods.Length; i++)
        {
            fields.Add(new($"allowed_payment_method_types[{i}]", offer.SupportedPaymentMethods[i]));
        }

        return fields;
    }

    public bool VerifyWebhookSignature(string payload, string? stripeSignatureHeader, DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(_options.WebhookSecret) ||
            string.IsNullOrWhiteSpace(payload) ||
            string.IsNullOrWhiteSpace(stripeSignatureHeader))
        {
            return false;
        }

        return VerifyWebhookSignature(payload, stripeSignatureHeader, _options.WebhookSecret, utcNow);
    }

    public static bool VerifyWebhookSignature(
        string payload,
        string stripeSignatureHeader,
        string webhookSecret,
        DateTimeOffset? utcNow = null,
        int toleranceSeconds = 300)
    {
        if (string.IsNullOrWhiteSpace(payload) ||
            string.IsNullOrWhiteSpace(stripeSignatureHeader) ||
            string.IsNullOrWhiteSpace(webhookSecret))
        {
            return false;
        }

        long? timestamp = null;
        var signatures = new List<string>();

        foreach (var part in stripeSignatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2)
                continue;

            if (kv[0] == "t" && long.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTs))
                timestamp = parsedTs;
            else if (kv[0] == "v1" && !string.IsNullOrWhiteSpace(kv[1]))
                signatures.Add(kv[1]);
        }

        if (timestamp is null || signatures.Count == 0)
            return false;

        var nowUnix = (utcNow ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - timestamp.Value) > toleranceSeconds)
            return false;

        var signedPayload = $"{timestamp.Value}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(webhookSecret));
        var expectedBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload));

        foreach (var sigHex in signatures)
        {
            try
            {
                var actualBytes = Convert.FromHexString(sigHex);
                if (actualBytes.Length == expectedBytes.Length &&
                    CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
                {
                    return true;
                }
            }
            catch (FormatException)
            {
                // Ignora assinatura malformada
            }
        }

        return false;
    }

    private static string? ExtractStripeError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                return msg.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
