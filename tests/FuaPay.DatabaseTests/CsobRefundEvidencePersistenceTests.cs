using System.Data.Common;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

using Npgsql;

namespace FuaPay.DatabaseTests;

public sealed class CsobRefundEvidencePersistenceTests(WebApplicationFactory<Program> factory) :
    IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, false, 9)]
    [InlineData(false, false, 10)]
    [InlineData(true, false, 10)]
    [InlineData(true, true, 10)]
    public async Task VerifiedObservation_RoundTripsIndependentlyOfLaterRollback(
        bool job, bool partial, int status)
    {
        var scenario = await SeedAsync(job, partial);
        try
        {
            var observation = Observe(scenario, status);
            CsobRefundEvidence expected;
            using (var write = factory.Services.CreateScope())
            {
                var store = write.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>();
                Assert.Null(await store.FindAsync(scenario.AttemptId));
                expected = await store.RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, observation);
                Assert.Equal(scenario.PaymentId, expected.OriginalPaymentId);
                Assert.Equal(scenario.AdminId, expected.AdministratorUserId);
                Assert.Equal(scenario.Amount, expected.AmountMinorUnits);
                Assert.Equal(partial, expected.IsPartial);
                Assert.Equal(status, expected.PaymentStatus);
                Assert.Equal(scenario.Reference, expected.ProviderReference);
            }

            // Real subsequent PostgreSQL transaction, with a saved mutation followed by rollback.
            using (var confirmation = factory.Services.CreateScope())
            {
                var services = confirmation.ServiceProvider;
                var attempts = services.GetRequiredService<ISettlementReturnProviderAttemptRepository>();
                var returns = services.GetRequiredService<ISettlementReturnRepository>();
                var tx = services.GetRequiredService<IApplicationTransaction>();
                await Assert.ThrowsAsync<DeliberateRollbackException>(() =>
                    tx.ExecuteAsync<int>(async ct =>
                    {
                        var attempt = Assert.IsType<SettlementReturnProviderAttempt>(await attempts.FindByIdAsync(scenario.AttemptId, ct));
                        attempt.Confirm(Now.AddSeconds(5));
                        await attempts.SaveAsync(attempt, ct);
                        var returned = Assert.IsType<SettlementReturn>(await returns.FindByIdAsync(scenario.ReturnId, ct));
                        returned.Complete(Now.AddSeconds(5));
                        await returns.SaveAsync(returned, ct);
                        throw new DeliberateRollbackException();
                    }));
            }

            using (var retry = factory.Services.CreateScope())
            {
                var services = retry.ServiceProvider;
                var store = services.GetRequiredService<ICsobRefundEvidenceStore>();
                Assert.Equal(expected, await store.FindAsync(scenario.AttemptId));
                Assert.Equal(expected, await store.RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, observation));
                var attempts = services.GetRequiredService<ISettlementReturnProviderAttemptRepository>();
                var attempt = Assert.IsType<SettlementReturnProviderAttempt>(await attempts.FindByIdAsync(scenario.AttemptId));
                Assert.Equal(SettlementReturnProviderAttemptState.InProgress, attempt.State);
                attempt.MarkUncertain("Synthetic local confirmation failure", Now.AddSeconds(6));
                await attempts.SaveAsync(attempt);
                var returned = Assert.IsType<SettlementReturn>(await services.GetRequiredService<ISettlementReturnRepository>().FindByIdAsync(scenario.ReturnId));
                Assert.Equal(SettlementReturnState.InProgress, returned.State);
            }

            using var final = factory.Services.CreateScope();
            Assert.Equal(expected, await final.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(scenario.AttemptId));
            Assert.Equal(1, await CountAuditAsync(final.ServiceProvider, scenario.ReturnId));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData("request")]
    [InlineData("return")]
    [InlineData("reference")]
    [InlineData("amount")]
    [InlineData("mode")]
    [InlineData("time")]
    [InlineData("status")]
    [InlineData("fingerprint")]
    public async Task MismatchedObservation_DoesNotCreateEvidence(string mismatch)
    {
        var scenario = await SeedAsync(job: true, partial: true);
        try
        {
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>();
            var original = Observe(scenario);
            var observation = new CsobVerifiedRefundObservation(
                new CsobPaymentRefundResult(
                    mismatch == "reference" ? "another-payid" : scenario.Reference,
                    0, "OK", mismatch == "status" ? 8 : 10, null, null),
                mismatch == "amount" ? scenario.Amount + 1 : mismatch == "mode" ? null : scenario.Amount,
                original.RequestDttm, original.ResponseDttm,
                mismatch == "time" ? Now.AddSeconds(-1) : original.RequestStartedAt,
                original.ResponseReceivedAt, original.VerifiedAt,
                original.GatewayIdentity,
                mismatch == "fingerprint" ? "invalid" : original.GatewayKeyFingerprint);
            var failure = await Record.ExceptionAsync(() => store.RecordAsync(
                scenario.AttemptId,
                mismatch == "return" ? Guid.NewGuid() : scenario.ReturnId,
                mismatch == "request" ? Guid.NewGuid() : scenario.RequestId,
                observation));
            if (mismatch is "status" or "fingerprint")
            {
                Assert.IsType<InvalidDataException>(failure);
            }
            else
            {
                Assert.IsType<InvalidOperationException>(failure);
            }

            using var read = factory.Services.CreateScope();
            Assert.Null(await read.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(scenario.AttemptId));
            Assert.Equal(0, await CountAuditAsync(read.ServiceProvider, scenario.ReturnId));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task ConcurrentDuplicateObservation_FirstEvidenceCannotBeReplaced()
    {
        var scenario = await SeedAsync(job: true, partial: true);
        try
        {
            var observation = Observe(scenario);
            using var first = factory.Services.CreateScope();
            using var second = factory.Services.CreateScope();
            var result = await Task.WhenAll(
                first.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, observation),
                second.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, observation));
            Assert.Equal(result[0], result[1]);

            using (var conflict = factory.Services.CreateScope())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    conflict.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().RecordAsync(
                        scenario.AttemptId, scenario.ReturnId, scenario.RequestId, Observe(scenario, 9)));
            }

            using var read = factory.Services.CreateScope();
            Assert.Equal(result[0], await read.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(scenario.AttemptId));
            Assert.Equal(1, await CountAuditAsync(read.ServiceProvider, scenario.ReturnId));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvidenceCommitFault_FreshReadbackDistinguishesRollbackFromLostAcknowledgement(bool beforeCommit)
    {
        var scenario = await SeedAsync(job: false, partial: false);
        try
        {
            var fault = new CommitFault(beforeCommit);
            using var hooked = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));
            using (var write = hooked.Services.CreateScope())
            {
                var store = write.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>();
                fault.Armed = true;
                await Assert.ThrowsAsync<ApplicationCommitOutcomeUnknownException>(() =>
                    store.RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, Observe(scenario)));
                Assert.Equal(1, fault.Injections);
            }

            using var read = factory.Services.CreateScope();
            var services = read.ServiceProvider;
            var evidence = await services.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(scenario.AttemptId);
            if (beforeCommit)
            {
                Assert.Null(evidence);
            }
            else
            {
                Assert.Equal(scenario.RequestId, Assert.IsType<CsobRefundEvidence>(evidence).RequestId);
            }

            Assert.Equal(beforeCommit ? 0 : 1, await CountAuditAsync(services, scenario.ReturnId));
            var attempt = Assert.IsType<SettlementReturnProviderAttempt>(
                await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>().FindByIdAsync(scenario.AttemptId));
            Assert.Equal(SettlementReturnProviderAttemptState.InProgress, attempt.State);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task EvidenceCannotJoinFinancialTransaction_AndDatabaseRejectsIncompleteEvidence()
    {
        var scenario = await SeedAsync(job: false, partial: false);
        try
        {
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
                var store = scope.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>();
                await using var tx = await db.Database.BeginTransactionAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.RecordAsync(scenario.AttemptId, scenario.ReturnId, scenario.RequestId, Observe(scenario)));
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE payments.settlement_return_provider_attempts SET refund_evidence_version = 1 WHERE id = {scenario.AttemptId}"));
                Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                Assert.Equal("ck_payments_return_attempts_refund_evidence", error.ConstraintName);
                await tx.RollbackAsync();
            }

            using var read = factory.Services.CreateScope();
            Assert.Null(await read.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(scenario.AttemptId));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    private async Task<Scenario> SeedAsync(bool job, bool partial)
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var paymentId = Guid.NewGuid();
        var jobId = job ? Guid.NewGuid() : (Guid?)null;
        var customer = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var reference = Guid.NewGuid().ToString("N")[..15];
        var payment = new Payment(paymentId, customer,
            job ? PaymentPurposeType.Job : PaymentPurposeType.CreditTopUp,
            jobId, new Money(12_500), PaymentProvider.Csob, Now.AddMinutes(-3),
            creationRequestId: job ? null : Guid.NewGuid());
        payment.MarkPending(reference, Now.AddMinutes(-2));
        payment.Complete(Now.AddMinutes(-1));
        await services.GetRequiredService<IPaymentRepository>().AddAsync(payment);
        var amount = partial ? 2_500L : 12_500L;
        var returned = new SettlementReturn(Guid.NewGuid(), Guid.NewGuid(),
            job ? SettlementReturnKind.CardJob : SettlementReturnKind.CardTopUp,
            paymentId, jobId, customer, admin, new Money(amount), "Synthetic evidence fixture", Now.AddSeconds(-2));
        returned.Begin(Now.AddSeconds(-1));
        await services.GetRequiredService<ISettlementReturnRepository>().AddAsync(returned);
        var attempt = new SettlementReturnProviderAttempt(Guid.NewGuid(), returned.Id,
            PaymentProvider.Csob, SettlementReturnProviderOperation.Refund, reference, Now.AddSeconds(-1));
        attempt.Begin(Now);
        await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>().AddAsync(attempt);
        return new Scenario(paymentId, returned.Id, returned.RequestId, attempt.Id, admin, amount, partial, reference);
    }

    private static CsobVerifiedRefundObservation Observe(Scenario scenario, int status = 10) =>
        new(new CsobPaymentRefundResult(scenario.Reference, 0, "OK", status, null, null),
            scenario.Partial ? scenario.Amount : null,
            "20261130110001", "20261130110002",
            Now.AddSeconds(1).AddTicks(3), Now.AddSeconds(2).AddTicks(5), Now.AddSeconds(3).AddTicks(7),
            new string('a', 64), new string('b', 64));

    private static Task<int> CountAuditAsync(IServiceProvider services, Guid returnId) =>
        services.GetRequiredService<FuaPayDbContext>().Database.SqlQuery<int>(
            $"""
            SELECT count(*)::int AS "Value" FROM audit.events
            WHERE entity_type = 'settlement-return'
              AND entity_id = {returnId.ToString()}
              AND action = {EfCsobRefundEvidenceStore.RecordedAction}
            """).SingleAsync();

    private async Task DeleteAsync(Scenario scenario)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FuaPayDbContext>().Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM audit.events WHERE entity_type = 'settlement-return' AND entity_id = {scenario.ReturnId.ToString()};
            DELETE FROM payments.settlement_return_provider_attempts WHERE id = {scenario.AttemptId};
            DELETE FROM payments.settlement_returns WHERE id = {scenario.ReturnId};
            DELETE FROM payments.payments WHERE id = {scenario.PaymentId};
            """);
    }

    private sealed record Scenario(Guid PaymentId, Guid ReturnId, Guid RequestId, Guid AttemptId,
        Guid AdminId, long Amount, bool Partial, string Reference);

    private sealed class DeliberateRollbackException : Exception;

    private sealed class CommitFault(bool beforeCommit) : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public int Injections { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && beforeCommit)
            {
                Armed = false;
                Injections++;
                throw new IOException("Synthetic failure before PostgreSQL commit.");
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Armed && !beforeCommit)
            {
                Armed = false;
                Injections++;
                throw new IOException("Synthetic lost acknowledgement after PostgreSQL commit.");
            }

            return Task.CompletedTask;
        }
    }
}
