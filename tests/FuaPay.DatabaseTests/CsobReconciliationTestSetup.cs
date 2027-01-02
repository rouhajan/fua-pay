using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

using Microsoft.Extensions.DependencyInjection;

namespace FuaPay.DatabaseTests;

internal sealed class TestCsobKeys : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);

    public TestCsobKeys()
    {
        using var merchant = RSA.Create(2048);
        var directory = Directory.CreateTempSubdirectory("fuapay-c26-keys-");
        var privateKey = Path.Combine(directory.FullName, "merchant.pem");
        var publicKey = Path.Combine(directory.FullName, "gateway.pem");
        try
        {
            File.WriteAllText(privateKey, merchant.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(publicKey, _key.ExportSubjectPublicKeyInfoPem());
            Configuration = new CsobGatewayConfiguration(
                true, new Uri("https://csob.example.test/"), "M1MIPS0000",
                privateKey, publicKey, new Uri("https://fuapay.example.test/payments/csob/return"),
                900, TimeSpan.FromSeconds(30));
            Signature = new CsobGatewaySignature(Configuration);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public CsobGatewayConfiguration Configuration { get; }

    public CsobGatewaySignature Signature { get; }

    public string Sign(string value) =>
        Convert.ToBase64String(_key.SignData(Encoding.UTF8.GetBytes(value), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    public HttpResponseMessage Status(string payId, string dttm, int code, int status) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                payId,
                dttm,
                resultCode = code,
                resultMessage = "OK",
                paymentStatus = status,
                signature = Sign(FormattableString.Invariant($"{payId}|{dttm}|{code}|OK|{status}"))
            })
        };

    public CsobGatewayClient Client(HttpClient http, TimeProvider clock) =>
        new(http, Configuration, new CsobGatewayAvailability(true), Signature, clock);

    public void Dispose()
    {
        Signature.Dispose();
        _key.Dispose();
    }
}

internal static class CsobReconciliationTestSetup
{
    public static CsobPaymentReconciliationService CreateReconciliation(
        IServiceProvider services,
        ICsobVerifiedStatusClient client,
        TimeProvider clock,
        IPaymentRepository? payments = null,
        IPaymentInitiationRepository? initiations = null,
        ICsobClaimedPaymentSettlement? settlement = null,
        IApplicationTransaction? transaction = null,
        ICsobPaymentMutationFence? fence = null,
        ICsobPaymentCommitReader? readback = null) =>
        new(
            client,
            services.GetRequiredService<ICsobPaidEvidenceStore>(),
            fence ?? services.GetRequiredService<ICsobPaymentMutationFence>(),
            readback ?? services.GetRequiredService<ICsobPaymentCommitReader>(),
            payments ?? services.GetRequiredService<IPaymentRepository>(),
            initiations ?? services.GetRequiredService<IPaymentInitiationRepository>(),
            services.GetRequiredService<ICsobVerifiedReturnEvidenceReader>(),
            services.GetRequiredService<ICsobExpiryCorrectionGuard>(),
            settlement ?? (ICsobClaimedPaymentSettlement)services.GetRequiredService<PaymentSettlementService>(),
            transaction ?? services.GetRequiredService<IApplicationTransaction>(),
            clock,
            services.GetRequiredService<IAuditTrail>());

    public static async Task<CsobPaymentRecoveryClaim> SeedClaimAsync(
        IServiceProvider services, Guid paymentId, string payId, DateTimeOffset now)
    {
        var db = services.GetRequiredService<FuaPayDbContext>();
        var token = Guid.NewGuid();
        db.CsobPaymentRecoveries.Add(new CsobPaymentRecoveryEntity
        {
            PaymentId = paymentId,
            ProviderReference = payId,
            State = (int)PaymentReconciliationState.Leased,
            AttemptCount = 0,
            NextAttemptAt = now,
            LeaseToken = token,
            LeaseExpiresAt = now.AddMinutes(3),
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new CsobPaymentRecoveryClaim(paymentId, payId, 0, token, Version: 1);
    }

    // The settlement persistence tests exercise the transactional writer in
    // isolation. Worker integration tests use the real DB fence and RSA client.
    public static async Task<bool> CompleteCoreAsync(
        this IPaymentSettlementService service,
        VerifiedPaymentConfirmation confirmation,
        Guid paymentId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (confirmation.Provider != PaymentProvider.Csob)
        {
            return await service.CompleteAsync(confirmation, cancellationToken);
        }

        var claim = new CsobPaymentRecoveryClaim(paymentId, confirmation.ProviderReference, 0, Guid.NewGuid());
        var observation = new CsobVerifiedStatusObservation(
            confirmation.ProviderReference, 0, 7, "20261126120000", now, now, now, new string('a', 64), new string('b', 64));
        return (await ((ICsobClaimedPaymentSettlement)service).CompleteAsync(
            confirmation, claim, observation, new CoreTestFence(), new FixedClock(now), cancellationToken))!.Value;
    }

    public sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CoreTestFence : ICsobPaymentMutationFence
    {
        public Task<bool> LockCreatedBindingAsync(Guid paymentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CsobLockedClaim?> LockAsync(
            CsobPaymentRecoveryClaim claim,
            CsobVerifiedStatusObservation observation,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
            Task.FromResult<CsobLockedClaim?>(new CsobLockedClaim(
                clock.GetUtcNow().AddMinutes(1), observation.VerifiedAt, clock));
    }
}
