using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aplication.Billing;
using Domain.Enums;
using Microsoft.Extensions.Options;

namespace MyImgTools.UnitTests.Billing;

public class StripeBillingTests
{
    private sealed class MockStripeHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastFormBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastFormBody = await request.Content.ReadAsStringAsync(ct);

            var json = """{"id":"cs_test_12345","url":"https://checkout.stripe.com/c/pay/cs_test_12345"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public void BillingCatalog_ShouldProvideLocalizedPppPricingForUsBrAndLatam()
    {
        var usPaid = BillingCatalog.FindOffer(BillingCatalog.OfferPaidMonthly, BillingRegion.US);
        var brPaid = BillingCatalog.FindOffer(BillingCatalog.OfferPaidMonthly, BillingRegion.BR);
        var latamPaid = BillingCatalog.FindOffer(BillingCatalog.OfferPaidMonthly, BillingRegion.LATAM);

        Assert.NotNull(usPaid);
        Assert.NotNull(brPaid);
        Assert.NotNull(latamPaid);

        Assert.Equal("USD", usPaid!.Currency);
        Assert.Equal(1900, usPaid.UnitAmountCents);
        Assert.Equal("en-US", usPaid.Locale);

        Assert.Equal("BRL", brPaid!.Currency);
        Assert.Equal(3990, brPaid.UnitAmountCents);
        Assert.Equal("pt-BR", brPaid.Locale);

        Assert.Equal("USD", latamPaid!.Currency);
        Assert.Equal(900, latamPaid.UnitAmountCents);
        Assert.Equal("es-419", latamPaid.Locale);

        // Pacote de créditos no Brasil deve habilitar Pix + Cartão
        var brSmallPack = BillingCatalog.FindOffer(BillingCatalog.OfferCreditsSmall, BillingRegion.BR);
        Assert.NotNull(brSmallPack);
        Assert.Contains("pix", brSmallPack!.SupportedPaymentMethods);
        Assert.Contains("card", brSmallPack.SupportedPaymentMethods);

        // Tabela de custos por serviço deve diferenciar operações padrão vs IA vs Estúdio Pro
        var costs = BillingCatalog.GetServiceCosts();
        var localOptimize = costs.Single(c => c.OperationCode == "media.optimize");
        var localAiBg = costs.Single(c => c.OperationCode == "ai.remove_background_local");
        var proAudioBlock = costs.Single(c => c.OperationCode == "ai.social_tts_block");

        Assert.Equal(1, localOptimize.CreditsCost);
        Assert.Equal(2, localAiBg.CreditsCost);
        Assert.True(proAudioBlock.CreditsCost > localAiBg.CreditsCost);
    }

    [Fact]
    public async Task StripeBillingService_CreateCheckoutSession_ShouldSendFormWithPixAndMetadataForBrazil()
    {
        var handler = new MockStripeHandler();
        var options = Options.Create(new StripeOptions
        {
            SecretKey = "sk_test_fake_key",
            WebhookSecret = "whsec_test_secret"
        });

        var service = new StripeBillingService(new HttpClient(handler), options);
        var offer = BillingCatalog.FindOffer(BillingCatalog.OfferCreditsSmall, BillingRegion.BR)!;
        var userId = Guid.NewGuid();

        var result = await service.CreateCheckoutSessionAsync(userId, "cliente@br.com", offer);

        Assert.True(result.Succeeded);
        Assert.Equal("cs_test_12345", result.SessionId);
        Assert.Equal("https://checkout.stripe.com/c/pay/cs_test_12345", result.CheckoutUrl);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization?.Scheme);
        Assert.Contains("currency", handler.LastFormBody!);
        Assert.Contains("brl", handler.LastFormBody!);
        Assert.Contains("payment_method_types", handler.LastFormBody!);
        Assert.DoesNotContain("allowed_payment_method_types", handler.LastFormBody!);
        Assert.Contains("pix", handler.LastFormBody!);
        Assert.Contains(userId.ToString(), handler.LastFormBody!);
    }

    [Fact]
    public void StripeBillingService_VerifyWebhookSignature_ShouldValidateHmacAndRejectTamperedOrExpired()
    {
        const string secret = "whsec_unit_test_secret_123";
        const string payload = """{"id":"evt_1","type":"checkout.session.completed"}""";
        var now = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        var ts = now.ToUnixTimeSeconds();

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var sigHex = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{payload}"))).ToLowerInvariant();
        var header = $"t={ts},v1={sigHex}";

        Assert.True(StripeBillingService.VerifyWebhookSignature(payload, header, secret, now));
        Assert.False(StripeBillingService.VerifyWebhookSignature(payload + " ", header, secret, now));
        Assert.False(StripeBillingService.VerifyWebhookSignature(payload, $"t={ts - 600},v1={sigHex}", secret, now));
        Assert.False(StripeBillingService.VerifyWebhookSignature(payload, "t=invalid,v1=deadbeef", secret, now));
    }
}
