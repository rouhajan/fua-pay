using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FuaPay.DatabaseTests;

public sealed class CandidateSchemaUpgradeCanaryTests(WebApplicationFactory<Program> factory) :
    IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task RecordSyntheticEvidenceOnLegacyAttempt()
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await UpgradeCanary.AssertCoreAsync(services, SettlementReturnProviderAttemptState.InProgress);
        var store = services.GetRequiredService<ICsobRefundEvidenceStore>();
        Assert.Null(await store.FindAsync(UpgradeCanary.AttemptId));

        // Synthetic typed observation tests persistence only; not bank authority.
        var now = UpgradeCanary.Now;
        var observation = new CsobVerifiedRefundObservation(
            new CsobPaymentRefundResult(UpgradeCanary.Reference, 0, "OK", 10, null, null),
            null, "20261130110001", "20261130110002",
            now.AddSeconds(1), now.AddSeconds(2), now.AddSeconds(3),
            new string('a', 64), new string('b', 64));
        var evidence = await store.RecordAsync(UpgradeCanary.AttemptId, UpgradeCanary.ReturnId,
            UpgradeCanary.RequestId, observation);
        Assert.Equal(UpgradeCanary.Amount.MinorUnits, evidence.AmountMinorUnits);
        Assert.Equal(UpgradeCanary.PaymentId, evidence.OriginalPaymentId);
        Assert.Equal(10, evidence.PaymentStatus);
        using var read = factory.Services.CreateScope();
        Assert.Equal(evidence, await read.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(UpgradeCanary.AttemptId));
    }

    [Fact]
    public async Task ReadEvidenceAfterOldRepositoryUpdate()
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await UpgradeCanary.AssertCoreAsync(services, SettlementReturnProviderAttemptState.Uncertain);
        var evidence = Assert.IsType<CsobRefundEvidence>(
            await services.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(UpgradeCanary.AttemptId));
        Assert.Equal(UpgradeCanary.RequestId, evidence.RequestId);
        Assert.Equal(UpgradeCanary.PaymentId, evidence.OriginalPaymentId);
        Assert.Equal(UpgradeCanary.Amount.MinorUnits, evidence.AmountMinorUnits);
        Assert.Equal(10, evidence.PaymentStatus);
        Assert.Equal(new string('a', 64), evidence.GatewayIdentity);
        Assert.Equal(new string('b', 64), evidence.GatewayKeyFingerprint);
        var db = services.GetRequiredService<FuaPayDbContext>();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM audit.events
            WHERE entity_type = 'settlement-return'
              AND entity_id = {UpgradeCanary.ReturnId.ToString()}
              AND action = {EfCsobRefundEvidenceStore.RecordedAction}
            """).SingleAsync());
    }
}
