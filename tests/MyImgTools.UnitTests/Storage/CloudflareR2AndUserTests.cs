using System.Net;
using System.Text;
using Aplication.Caching;
using Aplication.Storage;
using Domain.Entities;
using Domain.Enums;
using MainApi.Security;

namespace MyImgTools.UnitTests.Storage;

public class CloudflareR2AndUserTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public byte[]? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsByteArrayAsync(ct);

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task CloudflareR2Storage_WhenConfigured_ShouldSendSignedS3v4PutToBucket()
    {
        var handler = new CapturingHandler();
        var options = new CloudflareR2Options
        {
            AccountId = "00000000000000000000000000000000",
            ServiceUrl = "https://00000000000000000000000000000000.r2.cloudflarestorage.com",
            BucketName = "myimagetools",
            AccessKeyId = "test-access-key",
            SecretAccessKey = "test-secret-key"
        };

        var storage = new CloudflareR2StorageService(new HttpClient(handler), options);
        var info = await storage.SaveAsync("bundles", "produto_shopee_ecommerce.zip", [1, 2, 3, 4], "application/zip");

        Assert.True(info.StoredInCloudflareR2);
        Assert.Equal("myimagetools", info.BucketName);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Put, handler.LastRequest!.Method);
        Assert.StartsWith("https://00000000000000000000000000000000.r2.cloudflarestorage.com/myimagetools/bundles/", handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("AWS4-HMAC-SHA256", handler.LastRequest.Headers.GetValues("Authorization").Single());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, handler.LastBody);
    }

    [Fact]
    public void UserAccount_ShouldRejectAdminKeyForStandardUser_AndPreventAdminDeactivation()
    {
        var hash = PasswordHasher.Hash("SenhaForte@123");
        Assert.True(PasswordHasher.Verify("SenhaForte@123", hash));
        Assert.False(PasswordHasher.Verify("SenhaErrada", hash));

        Assert.Throws<InvalidOperationException>(() =>
            new UserAccount("cliente1", "c1@test.com", hash, isAdmin: false, "media.read", adminKeyHash: "nao-pode"));

        var admin = new UserAccount("admin", "admin@test.com", hash, isAdmin: true, "users.manage", adminKeyHash: PasswordHasher.Hash("master-key"));
        Assert.True(admin.IsAdmin);
        Assert.Throws<InvalidOperationException>(() => admin.SetActive(false));
    }

    [Fact]
    public void RedisCacheService_EncodeRespCommand_ShouldProduceValidResp2Protocol()
    {
        var encoded = Encoding.UTF8.GetString(RedisCacheService.EncodeRespCommand(["SET", "myimgtools:k1", "ok", "EX", "300"]));
        Assert.Equal("*5\r\n$3\r\nSET\r\n$13\r\nmyimgtools:k1\r\n$2\r\nok\r\n$2\r\nEX\r\n$3\r\n300\r\n", encoded);
    }

    [Fact]
    public void UserPlanTier_ShouldAssignHigherRabbitMqPriorityToPayingCustomers()
    {
        Assert.Equal((byte)9, UserPlanTier.Paid.ToRabbitMqPriority());
        Assert.Equal((byte)1, UserPlanTier.Free.ToRabbitMqPriority());
        Assert.True(UserPlanTier.Paid.ToRabbitMqPriority() > UserPlanTier.Free.ToRabbitMqPriority());

        var user = new UserAccount("cli_free", "cli@test.com", PasswordHasher.Hash("123456"), isAdmin: false, "media.read");
        Assert.Equal(UserPlanTier.Free, user.PlanTier);
        Assert.Equal(10, user.CreditBalance);
        user.UpdatePlanTier(UserPlanTier.Paid);
        Assert.Equal(UserPlanTier.Paid, user.PlanTier);
    }

    [Fact]
    public void UserAccount_CreditSystem_ShouldGrantConsumeAndPreventNegativeBalance()
    {
        var freeUser = new UserAccount("free_u", "free@test.com", PasswordHasher.Hash("123456"), isAdmin: false, "media.read");
        Assert.Equal(10, freeUser.CreditBalance);
        Assert.True(freeUser.HasSufficientCredits(10));
        Assert.False(freeUser.HasSufficientCredits(11));

        var paidUser = new UserAccount("paid_u", "paid@test.com", PasswordHasher.Hash("123456"), isAdmin: false, "media.read", planTier: UserPlanTier.Paid);
        Assert.Equal(500, paidUser.CreditBalance);

        var purchaseTx = freeUser.AddCredits(100, CreditTransactionType.Purchase, "Pacote 100 créditos", "stripe_pi_001");
        Assert.Equal(110, freeUser.CreditBalance);
        Assert.Equal(100, purchaseTx.Amount);
        Assert.Equal(110, purchaseTx.BalanceAfter);
        Assert.Equal(CreditTransactionType.Purchase, purchaseTx.Type);
        Assert.Equal("stripe_pi_001", purchaseTx.ExternalReference);

        var consumeTx = freeUser.ConsumeCredits(25, "Remoção de fundo IA (BiRefNet)", "job_001");
        Assert.Equal(85, freeUser.CreditBalance);
        Assert.Equal(-25, consumeTx.Amount);
        Assert.Equal(85, consumeTx.BalanceAfter);
        Assert.Equal(CreditTransactionType.Consumption, consumeTx.Type);

        Assert.Throws<InvalidOperationException>(() => freeUser.ConsumeCredits(90, "Saldo insuficiente"));
        Assert.Throws<ArgumentOutOfRangeException>(() => freeUser.AddCredits(0, CreditTransactionType.Purchase, "Inválido"));
        Assert.Throws<ArgumentOutOfRangeException>(() => freeUser.ConsumeCredits(-5, "Inválido"));
    }
}
