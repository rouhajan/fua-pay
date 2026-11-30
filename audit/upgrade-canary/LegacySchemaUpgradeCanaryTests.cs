using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Credits.Application;
using FuaPay.Web.Modules.Credits.Domain;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FuaPay.DatabaseTests;

// Synthetic fixture for a disposable database only. The existing assembly safety
// guard remains in force. No real bank calls, identities, or deployment.
internal static class UpgradeCanary
{
    internal static readonly Guid PaymentId = new("11111111-1111-4111-8111-111111111101");
    internal static readonly Guid PendingId = new("11111111-1111-4111-8111-111111111102");
    internal static readonly Guid OwnerId = new("11111111-1111-4111-8111-111111111103");
    internal static readonly Guid AccountId = new("11111111-1111-4111-8111-111111111104");
    internal static readonly Guid ReturnId = new("11111111-1111-4111-8111-111111111105");
    internal static readonly Guid RequestId = new("11111111-1111-4111-8111-111111111106");
    internal static readonly Guid AttemptId = new("11111111-1111-4111-8111-111111111107");
    internal static readonly Guid AdminId = new("11111111-1111-4111-8111-111111111108");
    internal static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    internal static readonly Money Amount = new(12_500);
    internal const string Reference = "audit-refund-01";

    internal static async Task RequireIsolatedDatabaseAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<FuaPayDbContext>();
        Assert.Equal("fuapay_audit_upgrade_ci",
            await db.Database.SqlQuery<string>($"SELECT current_database() AS \"Value\"").SingleAsync());
    }

    internal static async Task AssertCoreAsync(IServiceProvider services, SettlementReturnProviderAttemptState expected)
    {
        await RequireIsolatedDatabaseAsync(services);
        var payment = Assert.IsType<Payment>(await services.GetRequiredService<IPaymentRepository>().FindByIdAsync(PaymentId));
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(Amount, payment.Amount);
        Assert.Equal(Reference, payment.ProviderReference);
        Assert.Equal(OwnerId, payment.CustomerUserId);
        var returned = Assert.IsType<SettlementReturn>(await services.GetRequiredService<ISettlementReturnRepository>().FindByIdAsync(ReturnId));
        Assert.Equal(RequestId, returned.RequestId);
        Assert.Equal(Amount, returned.Amount);
        Assert.Equal(SettlementReturnState.InProgress, returned.State);
        var hold = Assert.IsType<CreditReturnHold>(await services.GetRequiredService<ICreditReturnHoldRepository>().FindBySettlementReturnIdAsync(ReturnId));
        Assert.Equal(Amount, hold.Amount);
        Assert.Equal(AccountId, hold.CreditAccountId);
        Assert.Equal(CreditReturnHoldState.Active, hold.State);
        var account = Assert.IsType<CreditAccount>(await services.GetRequiredService<ICreditAccountRepository>().FindByOwnerIdAsync(OwnerId, CancellationToken.None));
        Assert.Equal(Amount, account.Balance);
        var credit = Assert.Single(account.Movements);
        Assert.Equal(PaymentId, credit.OperationId);
        Assert.Equal(CreditMovementType.Credit, credit.Type);
        Assert.Equal(Amount, credit.Amount);
        var attempt = Assert.IsType<SettlementReturnProviderAttempt>(await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>().FindByIdAsync(AttemptId));
        Assert.Equal(expected, attempt.State);
        Assert.Equal(ReturnId, attempt.SettlementReturnId);
        Assert.Equal(Reference, attempt.ProviderReference);
        var db = services.GetRequiredService<FuaPayDbContext>();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM payments.csob_payment_reconciliation
            WHERE payment_id = {PendingId} AND state = 1 AND attempt_count = 0
            """).SingleAsync());
    }
}

public sealed class LegacySchemaUpgradeCanaryTests(WebApplicationFactory<Program> factory) :
    IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task SeedLegacyRows()
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await UpgradeCanary.RequireIsolatedDatabaseAsync(services);
        var payments = services.GetRequiredService<IPaymentRepository>();
        var now = UpgradeCanary.Now;
        var payment = new Payment(UpgradeCanary.PaymentId, UpgradeCanary.OwnerId,
            PaymentPurposeType.CreditTopUp, null, UpgradeCanary.Amount, PaymentProvider.Csob,
            now.AddMinutes(-5), Guid.NewGuid());
        payment.MarkPending(UpgradeCanary.Reference, now.AddMinutes(-4));
        payment.Complete(now.AddMinutes(-3));
        await payments.AddAsync(payment);

        var pending = new Payment(UpgradeCanary.PendingId, UpgradeCanary.OwnerId,
            PaymentPurposeType.CreditTopUp, null, UpgradeCanary.Amount, PaymentProvider.Csob,
            now.AddMinutes(-5), Guid.NewGuid());
        pending.MarkPending("audit-pending01", now.AddMinutes(-4));
        await payments.AddAsync(pending);

        var account = new CreditAccount(UpgradeCanary.AccountId, UpgradeCanary.OwnerId);
        account.Credit(payment.Id, payment.Amount, now.AddMinutes(-3), "Synthetic original credit");
        await services.GetRequiredService<ICreditAccountRepository>().AddAsync(account, CancellationToken.None);

        var returned = new SettlementReturn(UpgradeCanary.ReturnId, UpgradeCanary.RequestId,
            SettlementReturnKind.CardTopUp, payment.Id, null, payment.CustomerUserId,
            UpgradeCanary.AdminId, payment.Amount, "Synthetic upgrade canary", now.AddMinutes(-2));
        returned.Begin(now.AddMinutes(-1));
        await services.GetRequiredService<ISettlementReturnRepository>().AddAsync(returned);
        await services.GetRequiredService<ICreditReturnHoldRepository>().AddAsync(
            new CreditReturnHold(returned.Id, account.Id, returned.Amount, now.AddMinutes(-2)));

        var attempt = new SettlementReturnProviderAttempt(UpgradeCanary.AttemptId, returned.Id,
            PaymentProvider.Csob, SettlementReturnProviderOperation.Refund,
            UpgradeCanary.Reference, now.AddMinutes(-1));
        attempt.Begin(now);
        await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>().AddAsync(attempt);
        Assert.Equal(1, await services.GetRequiredService<ICsobPaymentRecoveryRepository>()
            .ScheduleLongOpenPaymentsAsync(now, now, 10));
        using var read = factory.Services.CreateScope();
        await UpgradeCanary.AssertCoreAsync(read.ServiceProvider, SettlementReturnProviderAttemptState.InProgress);
    }

    [Fact]
    public async Task VerifyLegacyRows()
    {
        using var scope = factory.Services.CreateScope();
        await UpgradeCanary.AssertCoreAsync(scope.ServiceProvider, SettlementReturnProviderAttemptState.InProgress);
    }

    [Fact]
    public async Task OldRepositoryUpdatesOnlyKnownFields()
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        await UpgradeCanary.AssertCoreAsync(services, SettlementReturnProviderAttemptState.InProgress);
        var repo = services.GetRequiredService<ISettlementReturnProviderAttemptRepository>();
        var attempt = Assert.IsType<SettlementReturnProviderAttempt>(await repo.FindByIdAsync(UpgradeCanary.AttemptId));
        attempt.MarkUncertain("Synthetic old repository update", UpgradeCanary.Now.AddSeconds(5));
        await repo.SaveAsync(attempt);
        using var read = factory.Services.CreateScope();
        await UpgradeCanary.AssertCoreAsync(read.ServiceProvider, SettlementReturnProviderAttemptState.Uncertain);
    }
}
