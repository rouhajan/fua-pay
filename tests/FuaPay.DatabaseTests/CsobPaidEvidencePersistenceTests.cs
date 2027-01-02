using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace FuaPay.DatabaseTests;

public sealed class CsobPaidEvidencePersistenceTests(WebApplicationFactory<Program> factory) :
    IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    private const long OrderNumber = 426001;

    [Theory]
    [InlineData(PaymentPurposeType.CreditTopUp, 7)]
    [InlineData(PaymentPurposeType.Job, 8)]
    public async Task Record_CommitsTypedEvidenceAcrossScopesWithoutChangingRecovery(
        PaymentPurposeType purpose,
        int status)
    {
        await WithPaymentAsync(
            async payment =>
            {
                var before = await ReadDiagnosticsAsync(payment.Id);
                var observation = Observe(payment, (CsobPaidStatus)status);

                var recorded = await RecordAsync(payment, observation);
                var readback = Assert.IsType<CsobPaidEvidenceState>(await FindAsync(payment.Id));

                Assert.Equal(recorded, readback);
                Assert.Equal(payment.Id, readback.FirstEvidence.PaymentId);
                Assert.Equal(PaymentProvider.Csob, readback.FirstEvidence.Provider);
                Assert.Equal(OrderNumber, readback.FirstEvidence.OrderNumber);
                Assert.Equal(payment.InitiationCorrelationId, readback.FirstEvidence.InitiationCorrelationId);
                Assert.Equal(purpose, readback.FirstEvidence.Purpose);
                Assert.Equal(new Money(12345), readback.FirstEvidence.ExpectedAmount);
                Assert.Equal(observation, readback.FirstEvidence.Observation);
                Assert.Equal(0, readback.FirstEvidence.Observation.ResultCode);
                Assert.Null(readback.UnresolvedConflict);
                Assert.Equal(before, await ReadDiagnosticsAsync(payment.Id));

                var description = Assert.Single(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-recorded"));
                Assert.Equal($"Verified CSOB payment/status 0/{status}.", description);
            },
            purpose);
    }

    [Fact]
    public async Task Record_SurvivesRollbackOfOtherTransactionAndRefusesToJoinIt()
    {
        await WithPaymentAsync(async payment =>
        {
            var before = await ReadDiagnosticsAsync(payment.Id);
            var observation = Observe(payment);

            await using var unrelatedScope = factory.Services.CreateAsyncScope();
            var services = unrelatedScope.ServiceProvider;
            var transaction = services.GetRequiredService<IApplicationTransaction>();
            var db = services.GetRequiredService<FuaPayDbContext>();
            var sameScope = services.GetRequiredService<ICsobPaidEvidenceStore>();

            await Assert.ThrowsAsync<DeliberateRollbackException>(() =>
                transaction.ExecuteAsync<int>(async ct =>
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        sameScope.RecordAsync(payment.Id, observation, ct));
                    Assert.Null(await FindAsync(payment.Id));

                    // This transaction writes only the payment row. The separate
                    // evidence commit owns the recovery row, not this payment row.
                    var affected = await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE payments.payments SET version = version + 1 WHERE id = {payment.Id}", ct);
                    Assert.Equal(1, affected);

                    var recorded = await RecordAsync(payment, observation);
                    Assert.Equal(recorded, await FindAsync(payment.Id));
                    throw new DeliberateRollbackException();
                }));

            Assert.Equal(observation, (await FindAsync(payment.Id))?.FirstEvidence.Observation);
            Assert.Equal(before, await ReadDiagnosticsAsync(payment.Id));
            Assert.Equal(1, await db.Payments.Where(row => row.Id == payment.Id).Select(row => row.Version).SingleAsync());
        });
    }

    [Fact]
    public async Task Record_ConcurrentPaidObservationsLeaveOneImmutableEvidenceAndAudit()
    {
        await WithPaymentAsync(async payment =>
        {
            var first = Observe(payment);
            var second = Observe(payment, CsobPaidStatus.Settled, minutesLater: 2);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<CsobPaidEvidenceState> CompeteAsync(CsobVerifiedPaidStatus observation)
            {
                await start.Task;
                return await RecordAsync(payment, observation);
            }

            var competitorA = CompeteAsync(first);
            var competitorB = CompeteAsync(second);
            start.SetResult();
            var results = await Task.WhenAll(competitorA, competitorB);

            var persisted = Assert.IsType<CsobPaidEvidenceState>(await FindAsync(payment.Id));
            Assert.Contains(persisted.FirstEvidence.Observation, new[] { first, second });
            Assert.All(results, result => Assert.Equal(persisted, result));
            Assert.Null(persisted.UnresolvedConflict);
            Assert.Single(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-recorded"));
        });
    }

    [Fact]
    public async Task Conflict_IsDurableAndUnaffectedByReplayOrRecoveryDiagnosticUpdate()
    {
        await WithPaymentAsync(async payment =>
        {
            var recorded = await RecordAsync(payment, Observe(payment));
            var contradiction = new CsobPaidEvidenceConflict(
                CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus,
                CreatedAt.AddMinutes(4),
                resultCode: 130,
                paymentStatus: 6);

            var flagged = await RecordConflictAsync(payment, contradiction);
            Assert.Equal(recorded.FirstEvidence, flagged.FirstEvidence);
            Assert.Equal(contradiction, flagged.UnresolvedConflict);

            var differentConflict = new CsobPaidEvidenceConflict(
                CsobPaidEvidenceConflictReason.GatewayAuthorityChanged, CreatedAt.AddMinutes(5));
            Assert.Equal(flagged, await RecordConflictAsync(payment, differentConflict));
            Assert.Equal(flagged, await RecordAsync(payment, Observe(payment, CsobPaidStatus.Settled, minutesLater: 6)));

            await using var scope = factory.Services.CreateAsyncScope();
            var recovery = scope.ServiceProvider.GetRequiredService<ICsobPaymentRecoveryRepository>();
            var claim = new CsobPaymentRecoveryClaim(payment.Id, payment.Reference, 2, payment.LeaseToken);
            Assert.True(await recovery.RescheduleAsync(
                claim,
                CreatedAt.AddMinutes(6),
                CreatedAt.AddMinutes(7),
                gatewayPaymentStatus: null,
                resultCode: null,
                error: "synthetic diagnostic update"));

            var diagnostics = await ReadDiagnosticsAsync(payment.Id);
            Assert.Equal((int)PaymentReconciliationState.RequiresAttention, diagnostics.State);
            Assert.Null(diagnostics.LastGatewayPaymentStatus);
            Assert.Null(diagnostics.LastResultCode);
            Assert.Equal(flagged, await FindAsync(payment.Id));
            Assert.Single(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-conflict"));
        });
    }

    [Fact]
    public async Task Record_FirstObservationAgainstCanonicalTerminalPaymentPersistsConflictTogether()
    {
        await WithPaymentAsync(
            async payment =>
            {
                var before = await ReadDiagnosticsAsync(payment.Id);
                var observation = Observe(payment);
                var result = await RecordAsync(payment, observation);

                Assert.Equal(observation, result.FirstEvidence.Observation);
                Assert.Equal(
                    new CsobPaidEvidenceConflict(CsobPaidEvidenceConflictReason.IncompatibleLocalState, observation.VerifiedAt),
                    result.UnresolvedConflict);
                Assert.Equal(result, await FindAsync(payment.Id));
                Assert.Equal(before, await ReadDiagnosticsAsync(payment.Id));
                Assert.Single(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-recorded"));
                Assert.Single(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-conflict"));
            },
            status: PaymentStatus.Expired);
    }

    [Fact]
    public async Task Record_ChangedGatewayAuthorityDoesNotReplaceFirstObservation()
    {
        await WithPaymentAsync(async payment =>
        {
            var recorded = await RecordAsync(payment, Observe(payment));
            var rotatedKey = Observe(payment, CsobPaidStatus.Settled, minutesLater: 3, key: 'c');
            var conflicted = await RecordAsync(payment, rotatedKey);

            Assert.Equal(recorded.FirstEvidence, conflicted.FirstEvidence);
            Assert.Equal(
                new CsobPaidEvidenceConflict(CsobPaidEvidenceConflictReason.GatewayAuthorityChanged, rotatedKey.VerifiedAt),
                conflicted.UnresolvedConflict);
            Assert.Equal(conflicted, await FindAsync(payment.Id));
        });
    }

    [Fact]
    public async Task Record_RejectsOtherReferenceAndMissingInitializedBinding()
    {
        await WithPaymentAsync(
            async payment =>
            {
                var before = await ReadDiagnosticsAsync(payment.Id);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RecordAsync(payment, Observe(payment, providerReference: "otherpayid")));
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RecordAsync(payment, Observe(payment)));

                Assert.Null(await FindAsync(payment.Id));
                Assert.Equal(before, await ReadDiagnosticsAsync(payment.Id));
                Assert.Empty(await EvidenceAuditsAsync(payment.Id, "payment.csob-paid-evidence-recorded"));
            },
            initialize: false);
    }

    [Fact]
    public async Task Find_LegacyPaidDiagnosticsAloneAreNotEvidence()
    {
        await WithPaymentAsync(async payment =>
        {
            var diagnostics = await ReadDiagnosticsAsync(payment.Id);
            Assert.Equal(0, diagnostics.LastResultCode);
            Assert.Equal(8, diagnostics.LastGatewayPaymentStatus);
            Assert.Null(await FindAsync(payment.Id));
        });
    }

    [Theory]
    [InlineData("partial", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("wrong-code", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("wrong-status", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("amount", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("reference", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("time", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("fingerprint", "ck_csob_reconciliation_paid_evidence")]
    [InlineData("conflict-without-evidence", "ck_csob_reconciliation_paid_evidence_conflict")]
    [InlineData("partial-conflict", "ck_csob_reconciliation_paid_evidence_conflict")]
    [InlineData("paid-is-not-conflict", "ck_csob_reconciliation_paid_evidence_conflict")]
    [InlineData("missing-conflict-time", "ck_csob_reconciliation_paid_evidence_conflict")]
    public async Task Schema_RejectsInconsistentEvidenceAndConflicts(
        string mutation,
        string constraint)
    {
        await WithPaymentAsync(async payment =>
        {
            var baseline = mutation is "partial" or "conflict-without-evidence"
                ? null
                : await RecordAsync(payment, Observe(payment));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
            var row = await db.CsobPaymentRecoveries.SingleAsync(item => item.PaymentId == payment.Id);
            switch (mutation)
            {
                case "partial":
                    row.PaidEvidenceVersion = 1;
                    break;
                case "wrong-code":
                    row.PaidEvidenceResultCode = 130;
                    break;
                case "wrong-status":
                    row.PaidEvidencePaymentStatus = 6;
                    break;
                case "amount":
                    row.PaidEvidenceAmountMinorUnits = 0;
                    break;
                case "reference":
                    row.PaidEvidenceProviderReference = "differentpayid";
                    break;
                case "time":
                    row.PaidEvidenceResponseReceivedAt = CreatedAt.AddMinutes(8);
                    break;
                case "fingerprint":
                    row.PaidEvidenceGatewayKeyFingerprint = new string('g', 64);
                    break;
                case "conflict-without-evidence":
                    row.PaidEvidenceConflictReason = (int)CsobPaidEvidenceConflictReason.IncompatibleLocalState;
                    row.PaidEvidenceConflictObservedAt = CreatedAt.AddMinutes(8);
                    break;
                case "partial-conflict":
                    row.PaidEvidenceConflictReason = (int)CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus;
                    row.PaidEvidenceConflictObservedAt = CreatedAt.AddMinutes(8);
                    row.PaidEvidenceConflictResultCode = 130;
                    break;
                case "paid-is-not-conflict":
                    row.PaidEvidenceConflictReason = (int)CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus;
                    row.PaidEvidenceConflictObservedAt = CreatedAt.AddMinutes(8);
                    row.PaidEvidenceConflictResultCode = 0;
                    row.PaidEvidenceConflictPaymentStatus = 8;
                    break;
                case "missing-conflict-time":
                    row.PaidEvidenceConflictReason = (int)CsobPaidEvidenceConflictReason.IncompatibleLocalState;
                    break;
                default:
                    throw new InvalidDataException(mutation);
            }

            var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var postgres = Assert.IsType<PostgresException>(exception.InnerException);
            Assert.Equal(PostgresErrorCodes.CheckViolation, postgres.SqlState);
            Assert.Equal(constraint, postgres.ConstraintName);
            Assert.Equal(baseline, await FindAsync(payment.Id));
        });
    }

    private static CsobVerifiedPaidStatus Observe(
        FixturePayment payment,
        CsobPaidStatus status = CsobPaidStatus.AwaitingSettlement,
        int minutesLater = 1,
        string? providerReference = null,
        char key = 'b')
    {
        var startedAt = CreatedAt.AddMinutes(minutesLater);
        return new CsobVerifiedPaidStatus(
            providerReference ?? payment.Reference,
            status,
            "20261124130100",
            startedAt,
            startedAt.AddSeconds(1),
            startedAt.AddSeconds(2),
            new string('a', 64),
            new string(key, 64));
    }

    private async Task<CsobPaidEvidenceState> RecordAsync(FixturePayment payment, CsobVerifiedPaidStatus observation)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICsobPaidEvidenceStore>()
            .RecordAsync(payment.Id, observation);
    }

    private async Task<CsobPaidEvidenceState> RecordConflictAsync(FixturePayment payment, CsobPaidEvidenceConflict conflict)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICsobPaidEvidenceStore>()
            .RecordConflictAsync(payment.Id, payment.Reference, conflict);
    }

    private async Task<CsobPaidEvidenceState?> FindAsync(Guid paymentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICsobPaidEvidenceStore>().FindAsync(paymentId);
    }

    private async Task<RecoveryDiagnostics> ReadDiagnosticsAsync(Guid paymentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
        return await db.CsobPaymentRecoveries.AsNoTracking()
            .Where(row => row.PaymentId == paymentId)
            .Select(row => new RecoveryDiagnostics(
                row.State, row.AttemptCount, row.NextAttemptAt, row.LeaseToken, row.LeaseExpiresAt, row.LastAttemptAt,
                row.LastBrowserReturnAt, row.VerifiedExpiryObservedAt, row.LastGatewayPaymentStatus, row.LastResultCode,
                row.LastError, row.UpdatedAt, row.CompletedAt))
            .SingleAsync();
    }

    private async Task<List<string>> EvidenceAuditsAsync(Guid paymentId, string action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
        return await db.AuditEvents.AsNoTracking()
            .Where(row => row.EntityType == "payment" && row.EntityId == paymentId.ToString() && row.Action == action)
            .Select(row => row.Description)
            .ToListAsync();
    }

    private async Task WithPaymentAsync(
        Func<FixturePayment, Task> test,
        PaymentPurposeType purpose = PaymentPurposeType.CreditTopUp,
        PaymentStatus status = PaymentStatus.Pending,
        bool initialize = true)
    {
        var paymentId = Guid.NewGuid();
        var fixture = new FixturePayment(paymentId, paymentId.ToString("N")[..15], Guid.NewGuid(), Guid.NewGuid());
        await using var fixtureScope = factory.Services.CreateAsyncScope();
        var services = fixtureScope.ServiceProvider;
        var db = services.GetRequiredService<FuaPayDbContext>();

        var payment = new Payment(
            paymentId,
            Guid.NewGuid(),
            purpose,
            purpose == PaymentPurposeType.Job ? Guid.NewGuid() : null,
            new Money(12345),
            PaymentProvider.Csob,
            CreatedAt,
            purpose == PaymentPurposeType.CreditTopUp ? Guid.NewGuid() : null);
        payment.MarkPending(fixture.Reference, CreatedAt);
        if (status == PaymentStatus.Expired)
        {
            payment.Expire(CreatedAt);
        }

        try
        {
            await services.GetRequiredService<IPaymentRepository>().AddAsync(payment);
            if (initialize)
            {
                var initiation = new PaymentInitiation(
                    paymentId, PaymentProvider.Csob, OrderNumber, fixture.InitiationCorrelationId, CreatedAt);
                initiation.Begin(CreatedAt);
                initiation.Complete(CreatedAt);
                db.PaymentInitiations.Add(EfPaymentInitiationRepository.ToEntity(initiation, version: 1));
            }

            db.CsobPaymentRecoveries.Add(new CsobPaymentRecoveryEntity
            {
                PaymentId = paymentId,
                ProviderReference = fixture.Reference,
                State = (int)PaymentReconciliationState.Leased,
                AttemptCount = 2,
                NextAttemptAt = CreatedAt,
                LeaseToken = fixture.LeaseToken,
                LeaseExpiresAt = CreatedAt.AddMinutes(10),
                LastAttemptAt = CreatedAt,
                LastBrowserReturnAt = CreatedAt,
                LastGatewayPaymentStatus = 8,
                LastResultCode = 0,
                LastError = "legacy diagnostic",
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
                Version = 1
            });
            await db.SaveChangesAsync();
            await test(fixture);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM audit.events WHERE entity_type = 'payment' AND entity_id = {paymentId.ToString()}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM payments.payments WHERE id = {paymentId}");
        }
    }

    private sealed record FixturePayment(Guid Id, string Reference, Guid InitiationCorrelationId, Guid LeaseToken);

    private sealed record RecoveryDiagnostics(
        int State,
        int AttemptCount,
        DateTimeOffset NextAttemptAt,
        Guid? LeaseToken,
        DateTimeOffset? LeaseExpiresAt,
        DateTimeOffset? LastAttemptAt,
        DateTimeOffset? LastBrowserReturnAt,
        DateTimeOffset? VerifiedExpiryObservedAt,
        int? LastGatewayPaymentStatus,
        int? LastResultCode,
        string? LastError,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? CompletedAt);

    private sealed class DeliberateRollbackException : Exception;
}
