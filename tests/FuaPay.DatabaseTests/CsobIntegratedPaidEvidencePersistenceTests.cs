using System.Data.Common;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Access.Application;
using FuaPay.Web.Modules.Access.Domain;
using FuaPay.Web.Modules.Credits.Application;
using FuaPay.Web.Modules.Credits.Domain;
using FuaPay.Web.Modules.Jobs.Application;
using FuaPay.Web.Modules.Jobs.Domain;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.ServiceUnits.Application;
using FuaPay.Web.Modules.ServiceUnits.Domain;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuaPay.DatabaseTests;

public sealed class CsobIntegratedPaidEvidencePersistenceTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private const long OriginalAmount = 12_500;
    private static readonly DateTimeOffset ObservedAt = new(2026, 11, 26, 11, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromSeconds(10);
    private static readonly CsobReconciliationConfiguration Recovery = new(
        Enabled: true,
        PollInterval: TimeSpan.FromSeconds(15),
        PendingMinimumAge: TimeSpan.FromMinutes(30),
        LeaseDuration: TimeSpan.FromMinutes(3),
        BaseBackoff: TimeSpan.FromSeconds(15),
        MaximumBackoff: TimeSpan.FromMinutes(3),
        MaximumAttempts: 14,
        BatchSize: 20);

    [Theory]
    [InlineData(PaymentPurposeType.CreditTopUp, 7)]
    [InlineData(PaymentPurposeType.CreditTopUp, 8)]
    [InlineData(PaymentPurposeType.Job, 7)]
    [InlineData(PaymentPurposeType.Job, 8)]
    public async Task SettlementRollback_RetainsTypedEvidenceAndFreshGetRecovers(
        PaymentPurposeType purpose, int status)
    {
        var scenario = Scenario.Create(purpose);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);

        try
        {
            await SeedAsync(scenario);
            using var bank = new Bank(keys, scenario.PayId, status);
            using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };

            await using (var worker = factory.Services.CreateAsyncScope())
            {
                var services = worker.ServiceProvider;
                var transaction = services.GetRequiredService<IApplicationTransaction>();
                var fault = new PrecommitFault(transaction, async () =>
                {
                    await AssertPaymentBindingAsync(services, scenario, PaymentStatus.Succeeded);
                    await AssertPaymentEffectsAsync(services, scenario, settled: true);
                });
                var settlement = ActivatorUtilities.CreateInstance<PaymentSettlementService>(services, fault, clock);
                var reconciliation = CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock, settlement: settlement);

                var cycle = await RunWorkerAsync(services, reconciliation, clock);
                if (fault.ObservationError is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault.ObservationError).Throw();
                }

                Assert.Equal(1, fault.Injections);
                Assert.Equal(1, cycle.RescheduledCount);
                Assert.Equal(0, cycle.CompletedCount);
                Assert.Equal(1, bank.Calls);
            }

            CsobPaidEvidence first;
            await using (var readback = factory.Services.CreateAsyncScope())
            {
                var services = readback.ServiceProvider;
                await AssertPaymentBindingAsync(services, scenario, PaymentStatus.Pending);
                await AssertPaymentEffectsAsync(services, scenario, settled: false);
                first = await AssertEvidenceAsync(services, scenario, status);
            }

            clock.Now = ObservedAt.AddMinutes(1);
            using var subsequentBank = new Bank(keys, scenario.PayId, status == 7 ? 8 : 7);
            using var subsequentHttp = new HttpClient(subsequentBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
            await using (var restarted = factory.Services.CreateAsyncScope())
            {
                var services = restarted.ServiceProvider;
                var service = CsobReconciliationTestSetup.CreateReconciliation(services, keys.Client(subsequentHttp, clock), clock);
                var result = await RunWorkerAsync(services, service, clock);
                Assert.Equal(1, result.CompletedCount);
                Assert.Equal(1, subsequentBank.Calls);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Succeeded);
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: true);
            Assert.Equal(first, await AssertEvidenceAsync(final.ServiceProvider, scenario, status));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LostAcknowledgementAfterRealCommit_UsesFreshLockedReadback(int lostAt)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 8);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };

        try
        {
            await SeedAsync(scenario);
            CsobPaymentRecoveryClaim claim;
            await using (var seedScope = factory.Services.CreateAsyncScope())
            {
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    seedScope.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            }

            var fault = new CommitFault(lostAt);
            using var hookedFactory = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            await using (var scope = hookedFactory.Services.CreateAsyncScope())
            {
                var services = scope.ServiceProvider;
                var reader = new ObservedCommitReader(services.GetRequiredService<ICsobPaymentCommitReader>());
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock, readback: reader);
                fault.Armed = true;

                var result = await service.ReconcileAsync(claim);

                Assert.True(result.StateChanged);
                Assert.Equal(1, fault.Injections);
                Assert.Equal(lostAt == 1 ? 1 : 0, reader.EvidenceReads);
                Assert.Equal(lostAt == 2 ? 1 : 0, reader.SettlementReads);
                Assert.Equal(1, bank.Calls);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Succeeded);
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: true);
            await AssertEvidenceAsync(final.ServiceProvider, scenario, 8);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task ExpiredClaimAfterGatewayResponse_CannotSettleAfterTakeover()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 7, held: true);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };

        try
        {
            await SeedAsync(scenario);
            await using var worker = factory.Services.CreateAsyncScope();
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                worker.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            var service = CsobReconciliationTestSetup.CreateReconciliation(worker.ServiceProvider, keys.Client(http, clock), clock);
            var first = service.ReconcileAsync(claim);
            await bank.Requested.Task.WaitAsync(BarrierTimeout);
            clock.Now = ObservedAt.AddMinutes(4);
            try
            {
                await using var takeover = factory.Services.CreateAsyncScope();
                var recovered = Assert.Single(await takeover.ServiceProvider
                    .GetRequiredService<ICsobPaymentRecoveryRepository>()
                    .ClaimDueAsync(clock.Now, TimeSpan.FromMinutes(3), 20));
                Assert.Equal(scenario.PaymentId, recovered.PaymentId);
                Assert.NotEqual(claim.LeaseToken, recovered.LeaseToken);
                bank.Release.TrySetResult();
                await Assert.ThrowsAsync<CsobRecoveryClaimExpiredException>(() => first.WaitAsync(BarrierTimeout));

                await AssertPaymentEffectsAsync(takeover.ServiceProvider, scenario, settled: false);
                await AssertEvidenceAsync(takeover.ServiceProvider, scenario, 7);
                using var nextBank = new Bank(keys, scenario.PayId, 8);
                using var nextHttp = new HttpClient(nextBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
                var retry = CsobReconciliationTestSetup.CreateReconciliation(takeover.ServiceProvider, keys.Client(nextHttp, clock), clock);
                Assert.True((await retry.ReconcileAsync(recovered)).StateChanged);
                Assert.Equal(1, nextBank.Calls);
            }
            finally
            {
                bank.Release.TrySetResult();
                await ((Task)first).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: true);
            await AssertEvidenceAsync(final.ServiceProvider, scenario, 7);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingStatus_IsDurableInBothArrivalOrders(bool terminalFirst)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        try
        {
            await SeedAsync(scenario);
            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                services, scenario.PaymentId, scenario.PayId, ObservedAt);

            async Task<CsobPaymentReconciliationResult> ObserveAsync(int outcome, ICsobClaimedPaymentSettlement? settlement = null)
            {
                using var bank = new Bank(keys, scenario.PayId, outcome);
                using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
                return await CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock, settlement: settlement).ReconcileAsync(claim);
            }

            if (terminalFirst)
            {
                var terminal = await ObserveAsync(6);
                Assert.Equal(PaymentStatus.Failed, terminal.PaymentStatus);
                await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => ObserveAsync(7));
            }
            else
            {
                await Assert.ThrowsAsync<DeliberateRollbackException>(() => ObserveAsync(7, new FailBeforeSettlement()));
                // Simulate an independently verified contradiction detected by a worker with an earlier clock.
                clock.Now = ObservedAt.AddSeconds(-5);
                await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => ObserveAsync(6));
            }

            var stored = Assert.IsType<CsobPaidEvidenceState>(await services.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
            Assert.Equal(CsobPaidStatus.AwaitingSettlement, stored.FirstEvidence.Observation.Status);
            var conflict = Assert.IsType<CsobPaidEvidenceConflict>(stored.UnresolvedConflict);
            Assert.Equal(clock.Now, conflict.ObservedAt);
            Assert.Equal(
                terminalFirst ? CsobPaidEvidenceConflictReason.IncompatibleLocalState : CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus,
                conflict.Reason);

            await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => ObserveAsync(8));
            var recovery = services.GetRequiredService<ICsobPaymentRecoveryRepository>();
            Assert.True(await recovery.MarkRequiresAttentionAsync(claim, ObservedAt.AddSeconds(1), 6, 0, "Verified conflict"));
            var returnText = $"{scenario.PayId}|20261126120002|130|Expired|6";
            var browserExpiry = new CsobVerifiedPaymentReturn(
                scenario.PayId, "20261126120002", 130, "Expired", 6, null, null, null, returnText, keys.Sign(returnText));
            await recovery.ScheduleFromReturnAsync(browserExpiry, ObservedAt.AddSeconds(2));
            var row = await services.GetRequiredService<FuaPayDbContext>().CsobPaymentRecoveries.AsNoTracking()
                .SingleAsync(item => item.PaymentId == scenario.PaymentId);
            Assert.Equal((int)PaymentReconciliationState.RequiresAttention, row.State);
            Assert.NotNull(row.VerifiedExpiryObservedAt);
            Assert.Equal(stored, await services.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
            await AssertPaymentBindingAsync(services, scenario, terminalFirst ? PaymentStatus.Failed : PaymentStatus.Pending);
            await AssertPaymentEffectsAsync(services, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvidenceCommitUncertainty_DoesNotStartSettlementWithoutPositiveReadback(bool rolledBack)
    {
        var scenario = Scenario.Create(PaymentPurposeType.Job);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 7);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };

        try
        {
            await SeedAsync(scenario);
            CsobPaymentRecoveryClaim claim;
            await using (var seedScope = factory.Services.CreateAsyncScope())
            {
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    seedScope.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            }

            var fault = new CommitFault(1, beforeCommit: rolledBack);
            using var hookedFactory = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            await using (var scope = hookedFactory.Services.CreateAsyncScope())
            {
                var services = scope.ServiceProvider;
                var reader = new ObservedCommitReader(services.GetRequiredService<ICsobPaymentCommitReader>(), failEvidence: !rolledBack);
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock, readback: reader);
                fault.Armed = true;

                if (rolledBack)
                {
                    await Assert.ThrowsAsync<CsobVerifiedStatusExpiredException>(() => service.ReconcileAsync(claim));
                }
                else
                {
                    await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => service.ReconcileAsync(claim));
                }

                Assert.Equal(1, fault.Injections);
                Assert.Equal(1, reader.EvidenceReads);
                Assert.Equal(0, reader.SettlementReads);
                Assert.Equal(1, bank.Calls);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Pending);
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: false);
            if (rolledBack)
            {
                Assert.Null(await final.ServiceProvider.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
            }
            else
            {
                await AssertEvidenceAsync(final.ServiceProvider, scenario, 7);
            }
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task EvidenceCommitted_LeaseExpiresWhilePostgresWaitsForRecoveryRow()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 7);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        try
        {
            await SeedAsync(scenario);
            await using var worker = factory.Services.CreateAsyncScope();
            var services = worker.ServiceProvider;
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(services, scenario.PaymentId, scenario.PayId, ObservedAt);
            var fence = new HeldFence(services.GetRequiredService<ICsobPaymentMutationFence>());
            var reconciler = CsobReconciliationTestSetup.CreateReconciliation(
                services, keys.Client(http, clock), clock, fence: fence);
            var attempt = reconciler.ReconcileAsync(claim);
            try
            {
                await fence.Arrived.Task.WaitAsync(BarrierTimeout);
                await using var blocker = factory.Services.CreateAsyncScope();
                var db = blocker.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
                await using var heldTransaction = await db.BeginTransactionAsync();
                await db.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM payments.csob_payment_reconciliation WHERE payment_id = {scenario.PaymentId} FOR UPDATE");
                fence.Release.TrySetResult();

                var blockedBackend = ((Npgsql.NpgsqlConnection)db.GetDbConnection()).ProcessID;
                using var proofBudget = new CancellationTokenSource(BarrierTimeout);
                await using var monitor = factory.Services.CreateAsyncScope();
                var monitorDb = monitor.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
                while (!await monitorDb.SqlQuery<bool>($"""
                    SELECT EXISTS (
                        SELECT FROM pg_stat_activity
                        WHERE {blockedBackend} = ANY(pg_blocking_pids(pid))
                    ) AS "Value"
                    """).SingleAsync(proofBudget.Token))
                {
                    proofBudget.Token.ThrowIfCancellationRequested();
                }

                clock.Now = ObservedAt.AddMinutes(4);
                await heldTransaction.CommitAsync();
                await Assert.ThrowsAsync<CsobRecoveryClaimExpiredException>(() => attempt.WaitAsync(BarrierTimeout));
            }
            finally
            {
                fence.Release.TrySetResult();
                await ((Task)attempt).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: false);
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Pending);
            await AssertEvidenceAsync(final.ServiceProvider, scenario, 7);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task LeaseExpiresInsideFinancialTransaction_RollsBackEveryEffect()
    {
        var scenario = Scenario.Create(PaymentPurposeType.Job);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 8);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        try
        {
            await SeedAsync(scenario);
            await using var worker = factory.Services.CreateAsyncScope();
            var services = worker.ServiceProvider;
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(services, scenario.PaymentId, scenario.PayId, ObservedAt);
            var payments = new ExpireAfterSave(
                services.GetRequiredService<IPaymentRepository>(), () => clock.Now = ObservedAt.AddMinutes(4));
            var settlement = ActivatorUtilities.CreateInstance<PaymentSettlementService>(services, payments, clock);
            var reconciler = CsobReconciliationTestSetup.CreateReconciliation(
                services, keys.Client(http, clock), clock, settlement: settlement);

            await Assert.ThrowsAsync<CsobRecoveryClaimExpiredException>(() => reconciler.ReconcileAsync(claim));
            Assert.Equal(1, payments.CompletedSaves);
            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: false);
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Pending);
            await AssertEvidenceAsync(final.ServiceProvider, scenario, 8);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatedAndSchedulerLocks_CanAcquireInBothArrivalOrders(bool schedulerFirst)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        try
        {
            await SeedAsync(scenario, initialized: false);
            await using var batch = factory.Services.CreateAsyncScope();
            await using var worker = factory.Services.CreateAsyncScope();
            var batchDb = batch.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
            var workerDb = worker.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
            await batchDb.OpenConnectionAsync();
            await workerDb.OpenConnectionAsync();
            var batchBackend = ((Npgsql.NpgsqlConnection)batchDb.GetDbConnection()).ProcessID;
            var workerBackend = ((Npgsql.NpgsqlConnection)workerDb.GetDbConnection()).ProcessID;
            var repository = batch.ServiceProvider.GetRequiredService<ICsobPaymentRecoveryRepository>();
            var fence = worker.ServiceProvider.GetRequiredService<ICsobPaymentMutationFence>();
            using var budget = new CancellationTokenSource(BarrierTimeout);

            if (!schedulerFirst)
            {
                await using var workerTx = await workerDb.BeginTransactionAsync(budget.Token);
                Assert.True(await fence.LockCreatedBindingAsync(scenario.PaymentId, budget.Token));
                Assert.Equal(0, await repository.ScheduleRecoverableUncertainAsync(ObservedAt, 20, budget.Token));
                await workerTx.CommitAsync(budget.Token);
                Assert.Equal(1, await repository.ScheduleRecoverableUncertainAsync(ObservedAt, 20, budget.Token));
            }
            else
            {
                await using var blocker = factory.Services.CreateAsyncScope();
                var blockDb = blocker.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
                await using var blockerTx = await blockDb.BeginTransactionAsync(budget.Token);
                var blockerBackend = ((Npgsql.NpgsqlConnection)blockDb.GetDbConnection()).ProcessID;
                await blockDb.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO payments.csob_payment_reconciliation
                        (payment_id, provider_reference, state, attempt_count, next_attempt_at,
                         created_at, updated_at, version)
                    VALUES ({scenario.PaymentId}, NULL, 3, 0, {ObservedAt}, {ObservedAt}, {ObservedAt}, 1)
                    """, budget.Token);

                var schedule = repository.ScheduleRecoverableUncertainAsync(ObservedAt, 20, budget.Token);
                await WaitForDbBlockingAsync(blockerBackend, batchBackend, budget.Token);
                await using var workerTx = await workerDb.BeginTransactionAsync(budget.Token);
                var acquire = fence.LockCreatedBindingAsync(scenario.PaymentId, budget.Token);
                await WaitForDbBlockingAsync(batchBackend, workerBackend, budget.Token);
                await blockerTx.CommitAsync(budget.Token);
                Assert.Equal(1, await schedule.WaitAsync(budget.Token));
                Assert.True(await acquire.WaitAsync(budget.Token));
                await workerTx.CommitAsync(budget.Token);
            }

            await using var final = factory.Services.CreateAsyncScope();
            var row = await final.ServiceProvider.GetRequiredService<FuaPayDbContext>()
                .CsobPaymentRecoveries.AsNoTracking().SingleAsync(row => row.PaymentId == scenario.PaymentId);
            Assert.Equal((int)PaymentReconciliationState.Scheduled, row.State);
            Assert.Equal(scenario.PayId, row.ProviderReference);
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    private async Task WaitForDbBlockingAsync(int blocker, int blocked, CancellationToken cancellationToken)
    {
        await using var monitor = factory.Services.CreateAsyncScope();
        var db = monitor.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
        while (!await db.SqlQuery<bool>($"SELECT {blocker} = ANY(pg_blocking_pids({blocked})) AS \"Value\"")
            .SingleAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    [Fact]
    public async Task LostSettlementAck_WithMissingCanonicalOutbox_RequiresAttention()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 8);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        try
        {
            await SeedAsync(scenario);
            CsobPaymentRecoveryClaim claim;
            await using (var seed = factory.Services.CreateAsyncScope())
            {
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(seed.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            }

            var fault = new CommitFault(2, afterCommit: async () =>
            {
                await using var independent = factory.Services.CreateAsyncScope();
                var services = independent.ServiceProvider;
                await AssertPaymentBindingAsync(services, scenario, PaymentStatus.Succeeded);
                await AssertPaymentEffectsAsync(services, scenario, settled: true);
                var removed = await services.GetRequiredService<FuaPayDbContext>().Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM notifications.outbox WHERE id = {scenario.PaymentId}");
                Assert.Equal(1, removed);
            });
            using var hooked = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            await using var worker = hooked.Services.CreateAsyncScope();
            var service = CsobReconciliationTestSetup.CreateReconciliation(worker.ServiceProvider, keys.Client(http, clock), clock);
            fault.Armed = true;

            await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => service.ReconcileAsync(claim));
            Assert.Equal(1, fault.Injections);
            Assert.Equal(1, bank.Calls);

            using var afterRestart = new Bank(keys, scenario.PayId, 8);
            using var retryHttp = new HttpClient(afterRestart, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
            await using (var restarted = factory.Services.CreateAsyncScope())
            {
                var retry = CsobReconciliationTestSetup.CreateReconciliation(
                    restarted.ServiceProvider, keys.Client(retryHttp, clock), clock);
                await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => retry.ReconcileAsync(claim));
                Assert.Equal(1, afterRestart.Calls);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentBindingAsync(final.ServiceProvider, scenario, PaymentStatus.Succeeded);
            Assert.Equal(1, await CountAsync(final.ServiceProvider,
                $"SELECT count(*)::int AS \"Value\" FROM credits.movements WHERE operation_id = {scenario.PaymentId}"));
            Assert.Equal(1, await CountAsync(final.ServiceProvider,
                $"SELECT count(*)::int AS \"Value\" FROM financial_documents.documents WHERE source_id = {scenario.PaymentId}"));
            Assert.Equal(0, await CountAsync(final.ServiceProvider,
                $"SELECT count(*)::int AS \"Value\" FROM notifications.outbox WHERE id = {scenario.PaymentId}"));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task OrdinaryConfirmationCannotSettleCsobWithoutClaim()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        try
        {
            await SeedAsync(scenario);
            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var settlement = services.GetRequiredService<IPaymentSettlementService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => settlement.CompleteAsync(
                new VerifiedPaymentConfirmation(PaymentProvider.Csob, scenario.PayId, new Money(OriginalAmount))));
            await AssertPaymentEffectsAsync(services, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task RealGatewayKeyChange_RecordsConflictWithoutFunding()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        using var rotated = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        try
        {
            await SeedAsync(scenario);
            await using var worker = factory.Services.CreateAsyncScope();
            var services = worker.ServiceProvider;
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(services, scenario.PaymentId, scenario.PayId, ObservedAt);
            using var first = new Bank(keys, scenario.PayId, 7);
            using var firstHttp = new HttpClient(first, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
            var original = CsobReconciliationTestSetup.CreateReconciliation(
                services, keys.Client(firstHttp, clock), clock, settlement: new FailBeforeSettlement());
            await Assert.ThrowsAsync<DeliberateRollbackException>(() => original.ReconcileAsync(claim));
            var evidence = await AssertEvidenceAsync(services, scenario, 7);

            using var second = new Bank(rotated, scenario.PayId, 8);
            using var secondHttp = new HttpClient(second, disposeHandler: false) { BaseAddress = rotated.Configuration.ApiBaseUri };
            var replay = CsobReconciliationTestSetup.CreateReconciliation(services, rotated.Client(secondHttp, clock), clock);
            await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => replay.ReconcileAsync(claim));

            var state = Assert.IsType<CsobPaidEvidenceState>(await services.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
            Assert.Equal(evidence, state.FirstEvidence);
            Assert.Equal(CsobPaidEvidenceConflictReason.GatewayAuthorityChanged, state.UnresolvedConflict?.Reason);
            Assert.Equal(1, first.Calls);
            Assert.Equal(1, second.Calls);
            await AssertPaymentEffectsAsync(services, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task DuplicateWorkersWithSameClaim_CommitOnlyOneFinancialEffect()
    {
        var scenario = Scenario.Create(PaymentPurposeType.Job);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var first = new Bank(keys, scenario.PayId, 7, held: true);
        using var second = new Bank(keys, scenario.PayId, 8, held: true);
        using var firstHttp = new HttpClient(first, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        using var secondHttp = new HttpClient(second, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        try
        {
            await SeedAsync(scenario);
            await using var a = factory.Services.CreateAsyncScope();
            await using var b = factory.Services.CreateAsyncScope();
            var claim = await CsobReconciliationTestSetup.SeedClaimAsync(a.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            var aTask = CsobReconciliationTestSetup.CreateReconciliation(a.ServiceProvider, keys.Client(firstHttp, clock), clock).ReconcileAsync(claim);
            var bTask = CsobReconciliationTestSetup.CreateReconciliation(b.ServiceProvider, keys.Client(secondHttp, clock), clock).ReconcileAsync(claim);
            using var budget = new CancellationTokenSource(BarrierTimeout);
            try
            {
                await Task.WhenAll(first.Requested.Task, second.Requested.Task).WaitAsync(budget.Token);
                first.Release.TrySetResult();
                second.Release.TrySetResult();
                var outcomes = await Task.WhenAll(aTask, bTask).WaitAsync(budget.Token);
                Assert.Single(outcomes, outcome => outcome.StateChanged);
                Assert.All(outcomes, outcome => Assert.Equal(PaymentStatus.Succeeded, outcome.PaymentStatus));
                Assert.Equal(1, first.Calls);
                Assert.Equal(1, second.Calls);
            }
            finally
            {
                first.Release.TrySetResult();
                second.Release.TrySetResult();
                await ((Task)Task.WhenAll(aTask, bTask)).ConfigureAwait(
                    ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            await using var final = factory.Services.CreateAsyncScope();
            await AssertPaymentEffectsAsync(final.ServiceProvider, scenario, settled: true);
            Assert.Equal(1, await CountAsync(final.ServiceProvider,
                $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_id = {scenario.PaymentId.ToString()} AND action = 'payment.csob-paid-evidence-recorded'"));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task LateVerifiedConflict_RemainsVisibleToOperatorAfterCompletion()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var firstBank = new Bank(keys, scenario.PayId, 6, held: true);
        using var nextBank = new Bank(keys, scenario.PayId, 7);
        using var firstHttp = new HttpClient(firstBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        using var nextHttp = new HttpClient(nextBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };

        try
        {
            await SeedAsync(scenario);
            await using var firstScope = factory.Services.CreateAsyncScope();
            var firstServices = firstScope.ServiceProvider;
            var firstReconciliation = CsobReconciliationTestSetup.CreateReconciliation(
                firstServices, keys.Client(firstHttp, clock), clock);
            var firstCycle = RunWorkerAsync(firstServices, firstReconciliation, clock);
            try
            {
                await firstBank.Requested.Task.WaitAsync(BarrierTimeout);
                await using (var claimed = factory.Services.CreateAsyncScope())
                {
                    var services = claimed.ServiceProvider;
                    var row = await services.GetRequiredService<FuaPayDbContext>().CsobPaymentRecoveries
                        .AsNoTracking().SingleAsync(item => item.PaymentId == scenario.PaymentId);
                    Assert.Equal((int)PaymentReconciliationState.Leased, row.State);
                    Assert.NotNull(row.LeaseToken);
                    await AssertPaymentEffectsAsync(services, scenario, settled: false);
                }

                clock.Now = ObservedAt.AddMinutes(4);
                await using (var secondScope = factory.Services.CreateAsyncScope())
                {
                    var services = secondScope.ServiceProvider;
                    var reconciliation = CsobReconciliationTestSetup.CreateReconciliation(
                        services, keys.Client(nextHttp, clock), clock);
                    var cycle = await RunWorkerAsync(services, reconciliation, clock);
                    Assert.Equal(1, cycle.ClaimedCount);
                    Assert.Equal(1, cycle.CompletedCount);
                    Assert.Equal(1, nextBank.Calls);
                }

                CsobPaidEvidence firstEvidence;
                await using (var completed = factory.Services.CreateAsyncScope())
                {
                    var services = completed.ServiceProvider;
                    var row = await services.GetRequiredService<FuaPayDbContext>().CsobPaymentRecoveries
                        .AsNoTracking().SingleAsync(item => item.PaymentId == scenario.PaymentId);
                    Assert.Equal((int)PaymentReconciliationState.Completed, row.State);
                    await AssertPaymentBindingAsync(services, scenario, PaymentStatus.Succeeded);
                    await AssertPaymentEffectsAsync(services, scenario, settled: true);
                    firstEvidence = await AssertEvidenceAsync(services, scenario, 7);
                    Assert.DoesNotContain(await services.GetRequiredService<IPaymentReconciliationQueries>()
                        .ListOpenAsync(20), item => item.PaymentId == scenario.PaymentId);
                }

                firstBank.Release.TrySetResult();
                var late = await firstCycle.WaitAsync(BarrierTimeout);
                Assert.Equal(1, firstBank.Calls);
                Assert.Equal(1, late.ClaimedCount);
                Assert.Equal(0, late.CompletedCount);
                Assert.Equal(0, late.RescheduledCount);
                Assert.Equal(1, late.RequiresAttentionCount + late.LostClaimCount);

                await using var final = factory.Services.CreateAsyncScope();
                var readback = final.ServiceProvider;
                var evidence = Assert.IsType<CsobPaidEvidenceState>(await readback
                    .GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
                Assert.Equal(firstEvidence, evidence.FirstEvidence);
                var conflict = Assert.IsType<CsobPaidEvidenceConflict>(evidence.UnresolvedConflict);
                Assert.Equal(CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus, conflict.Reason);
                Assert.Equal<int?>(0, conflict.ResultCode);
                Assert.Equal<int?>(6, conflict.PaymentStatus);
                await AssertPaymentBindingAsync(readback, scenario, PaymentStatus.Succeeded);
                await AssertPaymentEffectsAsync(readback, scenario, settled: true);
                Assert.Equal(1, await CountAsync(readback,
                    $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_id = {scenario.PaymentId.ToString()} AND action = 'payment.csob-paid-evidence-conflict'"));
                var open = await readback.GetRequiredService<IPaymentReconciliationQueries>().ListOpenAsync(20);
                Assert.True(open.Any(item => item.PaymentId == scenario.PaymentId &&
                    item.State == PaymentReconciliationState.RequiresAttention),
                    "C26C-RED: persisted conflict must be visible to operator.");
            }
            finally
            {
                firstBank.Release.TrySetResult();
                await ((Task)firstCycle).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task OperatorProjection_PrioritizesReviewWithoutChangingRecoveryRows()
    {
        var attention = Scenario.Create(PaymentPurposeType.CreditTopUp);
        var conflict = Scenario.Create(PaymentPurposeType.CreditTopUp);
        var scheduled = Scenario.Create(PaymentPurposeType.CreditTopUp);
        var leased = Scenario.Create(PaymentPurposeType.CreditTopUp);
        var scenarios = new[] { attention, conflict, scheduled, leased };
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt.AddSeconds(20));

        try
        {
            foreach (var scenario in scenarios)
            {
                await SeedAsync(scenario);
            }

            await using (var setup = factory.Services.CreateAsyncScope())
            {
                var services = setup.ServiceProvider;
                var recovery = services.GetRequiredService<ICsobPaymentRecoveryRepository>();
                var transaction = services.GetRequiredService<IApplicationTransaction>();
                var attentionClaim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, attention.PaymentId, attention.PayId, ObservedAt);
                var scheduledClaim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, scheduled.PaymentId, scheduled.PayId, ObservedAt);
                await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, leased.PaymentId, leased.PayId, ObservedAt);
                await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, conflict.PaymentId, conflict.PayId, clock.Now);

                Assert.True(await transaction.ExecuteAsync(ct => recovery.MarkRequiresAttentionAsync(
                    attentionClaim, ObservedAt.AddSeconds(10), 2, 0, "Synthetic manual review", ct)));
                Assert.True(await transaction.ExecuteAsync(ct => recovery.RescheduleAsync(
                    scheduledClaim, ObservedAt.AddSeconds(2), ObservedAt.AddSeconds(4), 2, 0,
                    "Synthetic retry", ct)));

                // Projection fixture: use the same local verifier and durable store as the
                // integrated RED, without asking the scheduler to change this live claim.
                var store = services.GetRequiredService<ICsobPaidEvidenceStore>();
                using var paidBank = new Bank(keys, conflict.PayId, 7);
                using var paidHttp = new HttpClient(paidBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
                var paid = await keys.Client(paidHttp, clock).GetVerifiedStatusAsync(conflict.PayId);
                var first = await store.RecordAsync(conflict.PaymentId, Assert.IsType<CsobVerifiedPaidStatus>(paid.GetPaidEvidence()));
                clock.Now = clock.Now.AddSeconds(1);
                using var otherBank = new Bank(keys, conflict.PayId, 6);
                using var otherHttp = new HttpClient(otherBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
                var other = await keys.Client(otherHttp, clock).GetVerifiedStatusAsync(conflict.PayId);
                Assert.Null(other.GetPaidEvidence());
                var flagged = await store.RecordConflictAsync(conflict.PaymentId, conflict.PayId,
                    new CsobPaidEvidenceConflict(CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus,
                        other.VerifiedAt, other.ResultCode, other.PaymentStatus));
                Assert.Equal(first.FirstEvidence, flagged.FirstEvidence);
                Assert.NotNull(flagged.UnresolvedConflict);
                Assert.Equal(1, paidBank.Calls);
                Assert.Equal(1, otherBank.Calls);
            }

            var ids = scenarios.Select(scenario => scenario.PaymentId).ToArray();
            async Task<(string Rows, int[] Audits)> SnapshotAsync()
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<FuaPayDbContext>();
                var rows = await db.CsobPaymentRecoveries.AsNoTracking()
                    .Where(row => ids.Contains(row.PaymentId)).OrderBy(row => row.PaymentId).ToArrayAsync();
                Assert.Equal(scenarios.Length, rows.Length);
                var audits = new List<int>();
                foreach (var scenario in scenarios)
                {
                    audits.Add(await CountAsync(services,
                        $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}"));
                    await AssertPaymentBindingAsync(services, scenario, PaymentStatus.Pending);
                    await AssertPaymentEffectsAsync(services, scenario, settled: false);
                }

                return (System.Text.Json.JsonSerializer.Serialize(rows), audits.ToArray());
            }

            var before = await SnapshotAsync();
            await using (var queryScope = factory.Services.CreateAsyncScope())
            {
                var services = queryScope.ServiceProvider;
                var db = services.GetRequiredService<FuaPayDbContext>();
                var raw = await db.CsobPaymentRecoveries.AsNoTracking()
                    .SingleAsync(row => row.PaymentId == conflict.PaymentId);
                Assert.Equal((int)PaymentReconciliationState.Leased, raw.State);
                Assert.NotNull(raw.LeaseToken);
                Assert.Null(raw.CompletedAt);
                Assert.NotNull(raw.PaidEvidenceConflictReason);
                var queries = services.GetRequiredService<IPaymentReconciliationQueries>();
                await using var readOnly = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
                var all = await queries.ListOpenAsync(20);
                Assert.Equal(new[] { attention.PaymentId, conflict.PaymentId, leased.PaymentId, scheduled.PaymentId },
                    all.Select(item => item.PaymentId).ToArray());
                Assert.Equal(new[] { PaymentReconciliationState.RequiresAttention, PaymentReconciliationState.RequiresAttention,
                    PaymentReconciliationState.Leased, PaymentReconciliationState.Scheduled },
                    all.Select(item => item.State).ToArray());
                Assert.Equal("Synthetic manual review", all[0].LastError);
                Assert.Equal("Synthetic retry", all[3].LastError);
                var item = all[1];
                Assert.Equal("Unresolved CSOB paid evidence conflict.", item.LastError);
                Assert.Equal(raw.AttemptCount, item.AttemptCount);
                Assert.Equal(raw.NextAttemptAt, item.NextAttemptAt);
                Assert.Equal(raw.LeaseExpiresAt, item.LeaseExpiresAt);
                Assert.Equal(raw.LastAttemptAt, item.LastAttemptAt);
                Assert.Equal(raw.LastGatewayPaymentStatus, item.LastGatewayPaymentStatus);
                Assert.Equal(raw.LastResultCode, item.LastResultCode);
                Assert.Equal(raw.UpdatedAt, item.UpdatedAt);
                var limited = await queries.ListOpenAsync(2);
                Assert.Equal(new[] { attention.PaymentId, conflict.PaymentId }, limited.Select(entry => entry.PaymentId).ToArray());
                Assert.Empty(db.ChangeTracker.Entries());
                await readOnly.CommitAsync();
            }

            var after = await SnapshotAsync();
            Assert.Equal(before.Rows, after.Rows);
            Assert.Equal(before.Audits, after.Audits);
        }
        finally
        {
            foreach (var scenario in scenarios)
            {
                await DeleteAsync(scenario);
            }
        }
    }

    [Theory]
    [InlineData(true, 0, 6)]
    [InlineData(false, 0, 1)]
    [InlineData(false, 130, 6)]
    public async Task NonpaidMutation_CommitUsesRemainingLeaseBudget(
        bool initialized, int resultCode, int status)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, status, resultCode: resultCode);
        using var http = new HttpClient(bank, disposeHandler: false)
        {
            BaseAddress = keys.Configuration.ApiBaseUri
        };

        try
        {
            await SeedAsync(scenario, initialized);
            CsobPaymentRecoveryClaim claim;
            int auditCount;
            await using (var seed = factory.Services.CreateAsyncScope())
            {
                var services = seed.ServiceProvider;
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, scenario.PaymentId, scenario.PayId, ObservedAt);
                var db = services.GetRequiredService<FuaPayDbContext>();
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE payments.csob_payment_reconciliation SET lease_expires_at = {ObservedAt.AddSeconds(2)} WHERE payment_id = {scenario.PaymentId}"));
                auditCount = await CountAsync(services,
                    $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}");
            }

            var fault = new CommitDeadlineProbe();
            using var hooked = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            Exception? outcome;
            await using (var scope = hooked.Services.CreateAsyncScope())
            {
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    scope.ServiceProvider, keys.Client(http, clock), clock);
                fault.Armed = true;
                outcome = await Record.ExceptionAsync(() => service.ReconcileAsync(claim));
            }

            Assert.Equal(1, bank.Calls);
            Assert.Equal(1, fault.Probes);
            await using var final = factory.Services.CreateAsyncScope();
            var readback = final.ServiceProvider;
            var payment = Assert.IsType<Payment>(await readback.GetRequiredService<IPaymentRepository>()
                .FindByIdAsync(scenario.PaymentId));
            var initiation = Assert.IsType<PaymentInitiation>(await readback
                .GetRequiredService<IPaymentInitiationRepository>().FindByPaymentIdAsync(scenario.PaymentId));

            Assert.True(fault.Cancelled,
                "The nonpaid mutation commit must use the remaining lease budget, not the longer outer budget.");
            Assert.IsAssignableFrom<OperationCanceledException>(outcome);
            Assert.Equal(initialized ? PaymentStatus.Pending : PaymentStatus.Created, payment.Status);
            Assert.Equal(initialized ? scenario.PayId : null, payment.ProviderReference);
            Assert.Equal(initialized ? PaymentInitiationState.Initialized : PaymentInitiationState.Uncertain,
                initiation.State);
            Assert.Equal(initialized ? null : scenario.PayId, initiation.ObservedProviderReference);
            Assert.Equal(auditCount, await CountAsync(readback,
                $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}"));
            await AssertPaymentEffectsAsync(readback, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(-1, -2)]
    [InlineData(int.MaxValue, int.MinValue)]
    public async Task SignedUnknownDiagnostic_RemainsDurableAndNeverAuthorizesSettlement(
        int resultCode, int status)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        try
        {
            await SeedAsync(scenario);
            CsobPaymentRecoveryClaim claim;
            CsobPaidEvidence first;
            await using (var seed = factory.Services.CreateAsyncScope())
            {
                var services = seed.ServiceProvider;
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, scenario.PaymentId, scenario.PayId, ObservedAt);
                using var bank = new Bank(keys, scenario.PayId, 7);
                using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
                var observation = await keys.Client(http, clock).GetVerifiedStatusAsync(scenario.PayId);
                first = (await services.GetRequiredService<ICsobPaidEvidenceStore>().RecordAsync(
                    scenario.PaymentId, Assert.IsType<CsobVerifiedPaidStatus>(observation.GetPaidEvidence()))).FirstEvidence;
            }

            clock.Now = ObservedAt.AddSeconds(1);
            using var unknownBank = new Bank(keys, scenario.PayId, status, resultCode: resultCode);
            using var unknownHttp = new HttpClient(unknownBank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
            await using (var observe = factory.Services.CreateAsyncScope())
            {
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    observe.ServiceProvider, keys.Client(unknownHttp, clock), clock);
                await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => service.ReconcileAsync(claim));
            }

            Assert.Equal(1, unknownBank.Calls);
            await using var final = factory.Services.CreateAsyncScope();
            var readback = final.ServiceProvider;
            var evidence = Assert.IsType<CsobPaidEvidenceState>(await readback.GetRequiredService<ICsobPaidEvidenceStore>()
                .FindAsync(scenario.PaymentId));
            Assert.Equal(first, evidence.FirstEvidence);
            var conflict = Assert.IsType<CsobPaidEvidenceConflict>(evidence.UnresolvedConflict);
            Assert.Equal(CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus, conflict.Reason);
            Assert.Equal<int?>(resultCode, conflict.ResultCode);
            Assert.Equal<int?>(status, conflict.PaymentStatus);
            await AssertPaymentBindingAsync(readback, scenario, PaymentStatus.Pending);
            await AssertPaymentEffectsAsync(readback, scenario, settled: false);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task HistoricalRandomNotificationIdentity_RequiresReviewWithoutDuplicatingEffects()
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, 8);
        using var http = new HttpClient(bank, disposeHandler: false) { BaseAddress = keys.Configuration.ApiBaseUri };
        var legacyNotificationId = Guid.NewGuid();

        try
        {
            await SeedAsync(scenario);
            CsobPaymentRecoveryClaim claim;
            await using (var setup = factory.Services.CreateAsyncScope())
            {
                var services = setup.ServiceProvider;
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    services, scenario.PaymentId, scenario.PayId, ObservedAt);
                var reconciler = CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock);
                Assert.True((await reconciler.ReconcileAsync(claim)).StateChanged);
                await AssertPaymentEffectsAsync(services, scenario, settled: true);

                // Model the historical random-ID notification only in this isolated fixture.
                Assert.Equal(1, await services.GetRequiredService<FuaPayDbContext>().Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE notifications.outbox SET id = {legacyNotificationId} WHERE id = {scenario.PaymentId}"));
            }

            await using (var retry = factory.Services.CreateAsyncScope())
            {
                var services = retry.ServiceProvider;
                var reconciler = CsobReconciliationTestSetup.CreateReconciliation(
                    services, keys.Client(http, clock), clock);
                await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(() => reconciler.ReconcileAsync(claim));
                Assert.Equal(CsobSettlementCommitState.Indeterminate,
                    await services.GetRequiredService<ICsobPaymentCommitReader>().ReadSettlementAsync(claim, CancellationToken.None));
            }

            Assert.Equal(2, bank.Calls);
            await using var final = factory.Services.CreateAsyncScope();
            var readback = final.ServiceProvider;
            await AssertPaymentBindingAsync(readback, scenario, PaymentStatus.Succeeded);
            await AssertPaymentEffectsAsync(readback, scenario, settled: true);
            Assert.Equal(1, await CountAsync(readback,
                $"SELECT count(*)::int AS \"Value\" FROM notifications.outbox WHERE id = {legacyNotificationId}"));
            Assert.Equal(0, await CountAsync(readback,
                $"SELECT count(*)::int AS \"Value\" FROM notifications.outbox WHERE id = {scenario.PaymentId}"));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(true, 0, 6, PaymentStatus.Failed)]
    [InlineData(false, 0, 1, PaymentStatus.Pending)]
    [InlineData(false, 130, 6, PaymentStatus.Expired)]
    public async Task NonpaidMutation_LostCommitAcknowledgementDoesNotRepeatCommittedEffects(
        bool initialized, int resultCode, int status, PaymentStatus expectedStatus)
    {
        var scenario = Scenario.Create(PaymentPurposeType.CreditTopUp);
        using var keys = new TestCsobKeys();
        var clock = new TestClock(ObservedAt);
        using var bank = new Bank(keys, scenario.PayId, status, resultCode: resultCode);
        using var http = new HttpClient(bank, disposeHandler: false)
        {
            BaseAddress = keys.Configuration.ApiBaseUri
        };

        try
        {
            await SeedAsync(scenario, initialized);
            CsobPaymentRecoveryClaim claim;
            await using (var seed = factory.Services.CreateAsyncScope())
            {
                claim = await CsobReconciliationTestSetup.SeedClaimAsync(
                    seed.ServiceProvider, scenario.PaymentId, scenario.PayId, ObservedAt);
            }

            // The first commit checks for evidence conflicts. The second commit
            // performs the nonpaid mutation; this fault runs after its real COMMIT.
            var fault = new CommitFault(2);
            using var hooked = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            await using (var scope = hooked.Services.CreateAsyncScope())
            {
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    scope.ServiceProvider, keys.Client(http, clock), clock);
                fault.Armed = true;
                Assert.NotNull(await Record.ExceptionAsync(() => service.ReconcileAsync(claim)));
            }

            Assert.Equal(1, fault.Injections);
            Assert.Equal(1, bank.Calls);
            int auditCount;
            await using (var committed = factory.Services.CreateAsyncScope())
            {
                var services = committed.ServiceProvider;
                await AssertPaymentBindingAsync(services, scenario, expectedStatus);
                await AssertPaymentEffectsAsync(services, scenario, settled: false);
                auditCount = await CountAsync(services,
                    $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}");
            }

            using var retryBank = new Bank(keys, scenario.PayId, status, resultCode: resultCode);
            using var retryHttp = new HttpClient(retryBank, disposeHandler: false)
            {
                BaseAddress = keys.Configuration.ApiBaseUri
            };
            await using (var retry = factory.Services.CreateAsyncScope())
            {
                var service = CsobReconciliationTestSetup.CreateReconciliation(
                    retry.ServiceProvider, keys.Client(retryHttp, clock), clock);
                var result = await service.ReconcileAsync(claim);
                Assert.Equal(expectedStatus, result.PaymentStatus);
                Assert.False(result.StateChanged);
            }

            Assert.Equal(1, retryBank.Calls);
            await using var final = factory.Services.CreateAsyncScope();
            var readback = final.ServiceProvider;
            await AssertPaymentBindingAsync(readback, scenario, expectedStatus);
            await AssertPaymentEffectsAsync(readback, scenario, settled: false);
            Assert.Equal(auditCount, await CountAsync(readback,
                $"SELECT count(*)::int AS \"Value\" FROM audit.events WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}"));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    private static async Task<CsobPaidEvidence> AssertEvidenceAsync(IServiceProvider services, Scenario scenario, int status)
    {
        var state = Assert.IsType<CsobPaidEvidenceState>(
            await services.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(scenario.PaymentId));
        Assert.Null(state.UnresolvedConflict);
        Assert.Equal(scenario.PaymentId, state.FirstEvidence.PaymentId);
        Assert.Equal(scenario.PayId, state.FirstEvidence.Observation.ProviderReference);
        Assert.Equal(0, state.FirstEvidence.Observation.ResultCode);
        Assert.Equal(status, (int)state.FirstEvidence.Observation.Status);
        Assert.Equal(new Money(OriginalAmount), state.FirstEvidence.ExpectedAmount);
        return state.FirstEvidence;
    }

    private static Task<CsobPaymentRecoveryCycleResult> RunWorkerAsync(
        IServiceProvider services, ICsobPaymentReconciliationService reconciliation, TimeProvider clock) =>
        new CsobPaymentRecoveryProcessor(
            services.GetRequiredService<ICsobPaymentRecoveryRepository>(), reconciliation,
            services.GetRequiredService<IApplicationTransaction>(), Recovery, clock,
            services.GetRequiredService<IAuditTrail>(), NullLogger<CsobPaymentRecoveryProcessor>.Instance).RunOnceAsync();

    private async Task SeedAsync(Scenario scenario, bool initialized = true)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var createdAt = ObservedAt.AddHours(-2);
        var user = new AccessUser(scenario.CustomerId, "Synthetic C25 Customer", "c25@example.test", createdAt);
        await services.GetRequiredService<IAccessUserRepository>().AddAsync(
            user,
            new ExternalIdentityKey("csob-evidence-tests", "fuapay", scenario.CustomerId.ToString("N")),
            CancellationToken.None);

        if (scenario.JobId is Guid jobId && scenario.UnitId is Guid unitId)
        {
            var unit = new ServiceUnit(
                unitId,
                $"S{unitId:N}"[..8].ToUpperInvariant(),
                "C26 synthetic service unit",
                ServiceType.ThreeDPrint,
                createdAt,
                ServiceUnitChangeActor.ForProcess("csob-evidence-tests"));
            await services.GetRequiredService<IServiceUnitRepository>().AddAsync(unit, CancellationToken.None);
            var job = new Job(
                jobId,
                TestJobData.NextJobNumber(),
                unitId,
                scenario.CustomerId,
                scenario.CustomerId,
                ServiceType.ThreeDPrint,
                "C26 synthetic job",
                "Direct payment fixture",
                new Money(OriginalAmount),
                createdAt);
            job.Publish(createdAt);
            await services.GetRequiredService<IJobRepository>().AddAsync(job, CancellationToken.None);
        }

        var payment = new Payment(
            scenario.PaymentId, scenario.CustomerId, scenario.Purpose, scenario.JobId,
            new Money(OriginalAmount), PaymentProvider.Csob, createdAt,
            creationRequestId: scenario.Purpose == PaymentPurposeType.CreditTopUp ? Guid.NewGuid() : null);
        var order = await services.GetRequiredService<IPaymentOrderNumberAllocator>().AllocateAsync();
        var initiation = new PaymentInitiation(payment.Id, PaymentProvider.Csob, order, Guid.NewGuid(), createdAt);
        initiation.Begin(createdAt);
        if (initialized)
        {
            initiation.Complete(createdAt);
        }
        else
        {
            initiation.MarkUncertain("Synthetic initial observation", createdAt, scenario.PayId);
        }

        var repository = services.GetRequiredService<IPaymentRepository>();
        await repository.AddPreparedAsync(payment, initiation);
        if (initialized)
        {
            payment.MarkPending(scenario.PayId, createdAt);
            await repository.SaveAsync(payment);
        }
    }

    private static async Task AssertPaymentBindingAsync(
        IServiceProvider services, Scenario scenario, PaymentStatus expected)
    {
        var payment = Assert.IsType<Payment>(
            await services.GetRequiredService<IPaymentRepository>().FindByIdAsync(scenario.PaymentId));
        var initiation = Assert.IsType<PaymentInitiation>(
            await services.GetRequiredService<IPaymentInitiationRepository>().FindByPaymentIdAsync(scenario.PaymentId));
        Assert.Equal(scenario.Purpose, payment.PurposeType);
        Assert.Equal(scenario.PayId, payment.ProviderReference);
        Assert.Equal(PaymentProvider.Csob, payment.Provider);
        Assert.Equal(expected, payment.Status);
        Assert.Equal(new Money(OriginalAmount), payment.Amount);
        Assert.Equal(payment.Id, initiation.PaymentId);
        Assert.Equal(PaymentProvider.Csob, initiation.Provider);
        Assert.Equal(PaymentInitiationState.Initialized, initiation.State);
        Assert.Null(initiation.ObservedProviderReference);
    }

    private static async Task AssertPaymentEffectsAsync(
        IServiceProvider services, Scenario scenario, bool settled)
    {
        var documents = settled ? 1 : 0;
        Assert.Equal(documents, await CountAsync(services, $"""
            SELECT count(*)::int AS "Value" FROM financial_documents.documents
            WHERE source_id = {scenario.PaymentId}
            """));
        Assert.Equal(documents, await CountAsync(services, $"""
            SELECT count(*)::int AS "Value" FROM audit.events
            WHERE entity_type = 'payment' AND entity_id = {scenario.PaymentId.ToString()}
              AND action = 'payment.succeeded'
            """));
        Assert.Equal(documents, await CountAsync(services, $"""
            SELECT count(*)::int AS "Value" FROM notifications.outbox
            WHERE recipient_user_id = {scenario.CustomerId}
            """));

        var account = await services.GetRequiredService<ICreditAccountRepository>()
            .FindByOwnerIdAsync(scenario.CustomerId, CancellationToken.None);
        if (scenario.JobId is Guid jobId)
        {
            var job = Assert.IsType<Job>(await services.GetRequiredService<IJobRepository>()
                .FindByIdAsync(jobId, CancellationToken.None));
            Assert.Equal(settled ? JobPaymentStatus.Paid : JobPaymentStatus.Unpaid, job.PaymentStatus);
            Assert.Equal(settled ? scenario.PaymentId : null, job.SettlementReferenceId);
            Assert.Null(account);
            Assert.Equal(0, await CountAsync(services, $"""
                SELECT count(*)::int AS "Value" FROM credits.movements
                WHERE operation_id = {scenario.PaymentId}
                """));
        }
        else if (settled)
        {
            Assert.NotNull(account);
            Assert.Equal(scenario.CustomerId, account.OwnerId);
            Assert.Equal(new Money(OriginalAmount), account.Balance);
            var credit = Assert.Single(account.Movements, movement => movement.Type == CreditMovementType.Credit);
            Assert.Equal(scenario.PaymentId, credit.OperationId);
            Assert.Equal(new Money(OriginalAmount), credit.Amount);
            Assert.Single(account.Movements);
        }
        else
        {
            Assert.Null(account);
            Assert.Equal(0, await CountAsync(services, $"""
                SELECT count(*)::int AS "Value" FROM credits.movements
                WHERE operation_id = {scenario.PaymentId}
                """));
        }
    }

    private static Task<int> CountAsync(IServiceProvider services, FormattableString query) =>
        services.GetRequiredService<FuaPayDbContext>().Database.SqlQuery<int>(query).SingleAsync();

    private async Task DeleteAsync(Scenario scenario)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database;
        await using var transaction = await db.BeginTransactionAsync();
        await db.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM audit.events
            WHERE entity_id IN ({scenario.PaymentId.ToString()},
                {(scenario.JobId ?? Guid.Empty).ToString()}, {(scenario.UnitId ?? Guid.Empty).ToString()});
            DELETE FROM financial_documents.documents WHERE source_id = {scenario.PaymentId};
            DELETE FROM notifications.outbox WHERE recipient_user_id = {scenario.CustomerId};
            DELETE FROM payments.payments WHERE id = {scenario.PaymentId};
            DELETE FROM jobs.jobs WHERE id = {scenario.JobId};
            DELETE FROM credits.movements WHERE account_id IN
                (SELECT id FROM credits.accounts WHERE owner_id = {scenario.CustomerId});
            DELETE FROM credits.accounts WHERE owner_id = {scenario.CustomerId};
            DELETE FROM service_units.units WHERE id = {scenario.UnitId};
            DELETE FROM access.external_identities WHERE user_id = {scenario.CustomerId};
            DELETE FROM access.users WHERE id = {scenario.CustomerId};
            """);
        await transaction.CommitAsync();
    }


    private sealed record Scenario(Guid PaymentId, Guid CustomerId, string PayId,
        PaymentPurposeType Purpose, Guid? JobId, Guid? UnitId)
    {
        public static Scenario Create(PaymentPurposeType purpose) =>
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("N")[..15], purpose,
                purpose == PaymentPurposeType.Job ? Guid.NewGuid() : null,
                purpose == PaymentPurposeType.Job ? Guid.NewGuid() : null);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Bank(TestCsobKeys keys, string payId, int status, bool held = false, int resultCode = 0) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Split('/');
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("status", path[4]);
            Assert.Equal(payId, Uri.UnescapeDataString(path[6]));
            Calls++;
            Requested.TrySetResult();
            if (held)
            {
                await Release.Task.WaitAsync(cancellationToken);
            }

            return keys.Status(payId, path[7], resultCode, status);
        }
    }

    private sealed class HeldFence(ICsobPaymentMutationFence inner) : ICsobPaymentMutationFence
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> LockCreatedBindingAsync(Guid paymentId, CancellationToken cancellationToken) =>
            inner.LockCreatedBindingAsync(paymentId, cancellationToken);

        public async Task<CsobLockedClaim?> LockAsync(CsobPaymentRecoveryClaim claim, CsobVerifiedStatusObservation observation,
            TimeProvider clock, CancellationToken cancellationToken)
        {
            Arrived.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await inner.LockAsync(claim, observation, clock, cancellationToken);
        }
    }

    private sealed class ExpireAfterSave(IPaymentRepository inner, Action expire) : IPaymentRepository
    {
        public int CompletedSaves { get; private set; }

        public Task<Payment?> FindByIdAsync(Guid paymentId, CancellationToken cancellationToken = default) =>
            inner.FindByIdAsync(paymentId, cancellationToken);

        public Task<Payment?> FindBlockingForJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
            inner.FindBlockingForJobAsync(jobId, cancellationToken);

        public Task<Payment?> FindByProviderReferenceAsync(PaymentProvider provider, string providerReference, CancellationToken cancellationToken = default) =>
            inner.FindByProviderReferenceAsync(provider, providerReference, cancellationToken);

        public Task<Payment?> FindByCreationRequestIdAsync(Guid creationRequestId, CancellationToken cancellationToken = default) =>
            inner.FindByCreationRequestIdAsync(creationRequestId, cancellationToken);

        public Task AddAsync(Payment payment, CancellationToken cancellationToken = default) =>
            inner.AddAsync(payment, cancellationToken);

        public Task AddPreparedAsync(Payment payment, PaymentInitiation initiation, CancellationToken cancellationToken = default) =>
            inner.AddPreparedAsync(payment, initiation, cancellationToken);

        public async Task SaveAsync(Payment payment, CancellationToken cancellationToken = default)
        {
            await inner.SaveAsync(payment, cancellationToken);
            if (payment.Status == PaymentStatus.Succeeded)
            {
                CompletedSaves++;
                expire();
            }
        }
    }

    private sealed class PrecommitFault(IApplicationTransaction inner, Func<Task> inspect) : IApplicationTransaction
    {
        public int Injections { get; private set; }
        public Exception? ObservationError { get; private set; }

        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(operation, cancellationToken);

        public Task<T> ExecuteWithCommitReadbackAsync<T>(
            Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default) =>
            inner.ExecuteWithCommitReadbackAsync<T>(async ct =>
            {
                await operation(ct);
                try
                {
                    await inspect();
                }
                catch (Exception ex)
                {
                    ObservationError = ex;
                    throw;
                }

                Injections++;
                throw new DeliberateRollbackException();
            }, cancellationToken);
    }

    private sealed class CommitDeadlineProbe : DbTransactionInterceptor
    {
        private int _commits;
        public bool Armed { get; set; }
        public bool Cancelled { get; private set; }
        public int Probes { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            // First transaction checks conflicts; the second owns the nonpaid mutation.
            if (Armed && Interlocked.Increment(ref _commits) == 2)
            {
                Probes++;
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Cancelled = true;
                    throw;
                }
            }

            return result;
        }
    }

    private sealed class CommitFault(int lostAt, bool beforeCommit = false, Func<Task>? afterCommit = null) : DbTransactionInterceptor
    {
        private int _commits;
        public bool Armed { get; set; }
        public int Injections { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (beforeCommit && Armed && Interlocked.Increment(ref _commits) == lostAt)
            {
                Injections++;
                throw new IOException("Synthetic failure before issuing COMMIT.");
            }

            return ValueTask.FromResult(result);
        }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!beforeCommit && Armed && Interlocked.Increment(ref _commits) == lostAt)
            {
                if (afterCommit is not null)
                {
                    await afterCommit();
                }

                Injections++;
                throw new IOException("Synthetic loss at the application boundary after PostgreSQL committed.");
            }
        }
    }

    private sealed class ObservedCommitReader(ICsobPaymentCommitReader inner, bool failEvidence = false) : ICsobPaymentCommitReader
    {
        public int EvidenceReads { get; private set; }
        public int SettlementReads { get; private set; }

        public Task<CsobPaidEvidenceState?> ReadEvidenceAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken)
        {
            EvidenceReads++;
            if (failEvidence)
            {
                throw new IOException("Synthetic primary readback unavailable.");
            }

            return inner.ReadEvidenceAsync(claim, cancellationToken);
        }

        public Task<CsobSettlementCommitState> ReadSettlementAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken)
        {
            SettlementReads++;
            return inner.ReadSettlementAsync(claim, cancellationToken);
        }
    }

    private sealed class FailBeforeSettlement : ICsobClaimedPaymentSettlement
    {
        public Task<bool?> CompleteAsync(VerifiedPaymentConfirmation confirmation, CsobPaymentRecoveryClaim claim,
            CsobVerifiedStatusObservation observation, ICsobPaymentMutationFence fence, TimeProvider clock, CancellationToken cancellationToken) =>
            throw new DeliberateRollbackException();
    }

    private sealed class DeliberateRollbackException : Exception;
}
