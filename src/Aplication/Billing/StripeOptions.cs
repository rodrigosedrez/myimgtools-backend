namespace Aplication.Billing;

public sealed class StripeOptions
{
    public const string SectionName = "Stripe";

    public string ApiBaseUrl { get; set; } = "https://api.stripe.com";
    public string SecretKey { get; set; } = string.Empty;
    public string PublishableKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string SuccessUrl { get; set; } = "http://localhost:8080/billing/success?session_id={CHECKOUT_SESSION_ID}";
    public string CancelUrl { get; set; } = "http://localhost:8080/billing/cancel";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey);
    public bool IsWebhookConfigured => !string.IsNullOrWhiteSpace(WebhookSecret);
}
