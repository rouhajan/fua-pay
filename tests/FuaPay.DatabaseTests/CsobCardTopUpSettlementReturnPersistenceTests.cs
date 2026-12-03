using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Credits.Application;
using FuaPay.Web.Modules.Credits.Domain;
using FuaPay.Web.Modules.Jobs.Application;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FuaPay.DatabaseTests;

public sealed class CsobCardTopUpSettlementReturnPersistenceTests :
    IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly DateTimeOffset TestTime =
        new(2026, 9, 25, 10, 0, 0, TimeSpan.Zero);

    private readonly WebApplicationFactory<Program> _factory;

    public CsobCardTopUpSettlementReturnPersistenceTests(
        WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ConfirmedReverse_DebitsConsumesAndCompletesExactlyOnce()
    {
        var scenario = await SeedAsync(12_500);
        var gateway = new DirectGateway();
        var command = Command(scenario);

        try
        {
            var first = await RunAsync(command, gateway);
            var replay = await RunAsync(command, gateway);

            Assert.Equal(
                CardTopUpSettlementReturnOutcome.ReverseCompleted,
                first.Outcome);
            Assert.Equal(first.SettlementReturnId, replay.SettlementReturnId);
            Assert.Equal(1, gateway.ReverseCalls);

            using var scope = _factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            var account = Assert.IsType<CreditAccount>(
                await services.GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(
                        scenario.CustomerUserId,
                        CancellationToken.None));
            Assert.Equal(Money.Zero, account.Balance);
            var debit = Assert.Single(
                account.Movements,
                item => item.Type == CreditMovementType.Debit);
            Assert.Equal(first.SettlementReturnId, debit.OperationId);
            Assert.Equal(
                $"Vrácení karetního dobití {scenario.PaymentId}",
                debit.Description);

            var settlementReturn = Assert.IsType<SettlementReturn>(
                await services.GetRequiredService<ISettlementReturnRepository>()
                    .FindByRequestIdAsync(command.RequestId));
            Assert.Equal(SettlementReturnState.Completed, settlementReturn.State);
            var hold = Assert.IsType<CreditReturnHold>(
                await services.GetRequiredService<ICreditReturnHoldRepository>()
                    .FindBySettlementReturnIdAsync(settlementReturn.Id));
            Assert.Equal(CreditReturnHoldState.Consumed, hold.State);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task ConcurrentStableRequest_SendsOneMutationAndOneDebit()
    {
        var scenario = await SeedAsync(12_500);
        var gateway = new CoordinatedGateway();
        var command = Command(scenario);

        try
        {
            var results = await Task.WhenAll(
                RunAsync(command, gateway),
                RunAsync(command, gateway));

            Assert.All(results, result => Assert.Equal(
                CardTopUpSettlementReturnOutcome.ReverseCompleted,
                result.Outcome));
            Assert.Equal(1, gateway.ReverseCalls);
            Assert.Equal(1, gateway.StatusCalls);

            using var scope = _factory.Services.CreateScope();
            var account = Assert.IsType<CreditAccount>(
                await scope.ServiceProvider
                    .GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(
                        scenario.CustomerUserId,
                        CancellationToken.None));
            Assert.Single(
                account.Movements,
                item => item.Type == CreditMovementType.Debit);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task AmbiguousMutation_KeepsHoldAndRestartIsStatusOnly()
    {
        var scenario = await SeedAsync(12_500);
        var ambiguous = new AmbiguousGateway();
        var command = Command(scenario);

        try
        {
            var first = await RunAsync(command, ambiguous);
            Assert.Equal(
                CardTopUpSettlementReturnOutcome.RequiresAttention,
                first.Outcome);
            Assert.Equal(1, ambiguous.ReverseCalls);

            var recovery = new StatusOnlyGateway();
            var replay = await RunAsync(command, recovery);
            Assert.Equal(
                CardTopUpSettlementReturnOutcome.ReverseCompleted,
                replay.Outcome);
            Assert.Equal(0, recovery.ReverseCalls);
            Assert.Equal(1, recovery.StatusCalls);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task InsufficientCredit_RollsBackReservationBeforeProviderMutation()
    {
        var scenario = await SeedAsync(1_000);
        var gateway = new DirectGateway();
        var command = Command(scenario);

        try
        {
            await Assert.ThrowsAsync<
                InsufficientAvailableCreditForReturnHoldException>(
                () => RunAsync(command, gateway));
            Assert.Equal(0, gateway.ReverseCalls);

            using var scope = _factory.Services.CreateScope();
            Assert.Null(await scope.ServiceProvider
                .GetRequiredService<ISettlementReturnRepository>()
                .FindByRequestIdAsync(command.RequestId));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Fact]
    public async Task ReturnReservationVersusConcurrentSpend_HasOneSafeWinner()
    {
        var scenario = await SeedAsync(12_500);
        var gateway = new DirectGateway();
        var command = Command(scenario);
        var spendOperationId = Guid.NewGuid();

        try
        {
            var returnTask = CaptureAsync(() => RunAsync(command, gateway));
            var spendTask = CaptureAsync(async () =>
            {
                using var scope = _factory.Services.CreateScope();
                return await scope.ServiceProvider
                    .GetRequiredService<CreditService>()
                    .DebitAsync(
                        scenario.CustomerUserId,
                        spendOperationId,
                        new Money(12_500),
                        "Concurrent spend");
            });

            await Task.WhenAll(returnTask, spendTask);
            var returnResult = await returnTask;
            var spendResult = await spendTask;
            Assert.NotEqual(returnResult.Succeeded, spendResult.Succeeded);
            Assert.True(
                returnResult.Error is null or
                    InsufficientAvailableCreditForReturnHoldException);
            Assert.True(
                spendResult.Error is null or InsufficientCreditException);

            using var verifyScope = _factory.Services.CreateScope();
            var account = Assert.IsType<CreditAccount>(
                await verifyScope.ServiceProvider
                    .GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(
                        scenario.CustomerUserId,
                        CancellationToken.None));
            Assert.Equal(Money.Zero, account.Balance);
            Assert.Single(
                account.Movements,
                item => item.Type == CreditMovementType.Debit);
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-type")]
    [InlineData("wrong-amount")]
    public async Task OriginalCreditMismatch_RejectsBeforeProviderOrReservation(
        string provenance)
    {
        var scenario = await SeedAsync(12_500, provenance);
        var gateway = new DirectGateway();
        var command = Command(scenario);

        try
        {
            CreditAccount before;
            using (var beforeScope = _factory.Services.CreateScope())
            {
                before = Assert.IsType<CreditAccount>(
                    await beforeScope.ServiceProvider
                        .GetRequiredService<ICreditAccountRepository>()
                        .FindByOwnerIdAsync(
                            scenario.CustomerUserId,
                            CancellationToken.None));
            }
            Assert.Equal(new Money(12_500), before.Balance);

            var result = await CaptureAsync(() => RunAsync(command, gateway));

            Assert.Equal(0, gateway.ReverseCalls);
            Assert.Equal(0, gateway.StatusCalls);
            Assert.False(result.Succeeded);
            var error = Assert.IsType<CardTopUpSettlementReturnNotAllowedException>(
                result.Error);
            Assert.Equal(scenario.PaymentId, error.OriginalPaymentId);

            using var verifyScope = _factory.Services.CreateScope();
            var services = verifyScope.ServiceProvider;
            Assert.Null(await services.GetRequiredService<ISettlementReturnRepository>()
                .FindByRequestIdAsync(command.RequestId));
            var after = Assert.IsType<CreditAccount>(
                await services.GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(
                        scenario.CustomerUserId,
                        CancellationToken.None));
            Assert.Equal(before.Balance, after.Balance);
            Assert.Equal(
                before.Movements.Select(m => (m.OperationId, m.Type, m.Amount)),
                after.Movements.Select(m => (m.OperationId, m.Type, m.Amount)));
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    private static async Task<Captured<T>> CaptureAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return new Captured<T>(true, await action(), null);
        }
        catch (Exception exception)
        {
            return new Captured<T>(false, default, exception);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("before-confirm")]
    [InlineData("after-confirm")]
    [InlineData("before-evidence")]
    [InlineData("after-evidence")]
    [InlineData("invalid-signature")]
    public async Task VerifiedRefund_PreservesEvidenceHoldAndExactlyOnceDebit(string mode)
    {
        var scenario = await SeedAsync(12_500);
        var command = Command(scenario);
        var fault = new RefundCommitFault(mode);
        using var bank = new SyntheticSignedRefundGateway(scenario.PayId, null, TestTime,
            fault.Arm, invalidRefundSignature: mode == "invalid-signature");
        using var hooked = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));

        try
        {
            var completed = mode is "none" or "after-confirm";
            var hasEvidence = mode is not ("before-evidence" or "invalid-signature");
            var expectedOutcome = completed ? CardTopUpSettlementReturnOutcome.RefundCompleted :
                CardTopUpSettlementReturnOutcome.RequiresAttention;
            var execution = new CsobRefundExecution(bank.Client, hooked.Services.GetRequiredService<IServiceScopeFactory>());
            var first = await RunAsync(command, bank.Client, hooked, execution);
            Assert.Equal(expectedOutcome, first.Outcome);
            Assert.Equal(mode is "none" or "invalid-signature" ? 0 : 1, fault.Injections);
            Assert.Equal(1, bank.ReverseCalls);
            Assert.Equal(1, bank.RefundCalls);
            Assert.Equal(0, bank.StatusCalls);

            async Task<CsobRefundEvidence?> ReadAsync()
            {
                using var scope = _factory.Services.CreateScope();
                var services = scope.ServiceProvider;
                var returned = Assert.IsType<SettlementReturn>(await services.GetRequiredService<ISettlementReturnRepository>()
                    .FindByRequestIdAsync(command.RequestId));
                Assert.Equal(completed ? SettlementReturnState.Completed : SettlementReturnState.RequiresAttention, returned.State);
                var hold = Assert.IsType<CreditReturnHold>(await services.GetRequiredService<ICreditReturnHoldRepository>()
                    .FindBySettlementReturnIdAsync(returned.Id));
                Assert.Equal(completed ? CreditReturnHoldState.Consumed : CreditReturnHoldState.Active, hold.State);
                var account = Assert.IsType<CreditAccount>(await services.GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(scenario.CustomerUserId, CancellationToken.None));
                Assert.Equal(completed ? Money.Zero : new Money(12_500), account.Balance);
                var debitCount = account.Movements.Count(item => item.Type == CreditMovementType.Debit);
                Assert.Equal(completed ? 1 : 0, debitCount);
                var attempts = await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>()
                    .ListBySettlementReturnIdAsync(returned.Id);
                var attempt = Assert.Single(attempts, item => item.Operation == SettlementReturnProviderOperation.Refund);
                Assert.Equal(completed ? SettlementReturnProviderAttemptState.Confirmed : SettlementReturnProviderAttemptState.Uncertain, attempt.State);
                var evidence = await services.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(attempt.Id);
                if (hasEvidence)
                {
                    var recorded = Assert.IsType<CsobRefundEvidence>(evidence);
                    Assert.Equal(command.RequestId, recorded.RequestId);
                    Assert.Equal(command.AdministratorUserId, recorded.AdministratorUserId);
                    Assert.Equal(scenario.PaymentId, recorded.OriginalPaymentId);
                    Assert.Equal(12_500, recorded.AmountMinorUnits);
                    Assert.False(recorded.IsPartial);
                    Assert.Equal(10, recorded.PaymentStatus);
                }
                else
                {
                    Assert.Null(evidence);
                }

                var count = await services.GetRequiredService<FuaPayDbContext>().Database.SqlQuery<int>(
                    $"""
                    SELECT count(*)::int AS "Value" FROM audit.events
                    WHERE entity_type = 'settlement-return' AND entity_id = {returned.Id.ToString()}
                      AND action = {EfCsobRefundEvidenceStore.RecordedAction}
                    """).SingleAsync();
                Assert.Equal(hasEvidence ? 1 : 0, count);
                return evidence;
            }

            var beforeReplay = await ReadAsync();
            var replay = await RunAsync(command, bank.Client, refundExecution:
                new CsobRefundExecution(bank.Client, _factory.Services.GetRequiredService<IServiceScopeFactory>()));
            Assert.Equal(expectedOutcome, replay.Outcome);
            Assert.Equal(first.SettlementReturnId, replay.SettlementReturnId);
            Assert.Equal(1, bank.ReverseCalls);
            Assert.Equal(1, bank.RefundCalls);
            Assert.Equal(completed ? 0 : 1, bank.StatusCalls);
            Assert.Equal(beforeReplay, await ReadAsync());
        }
        finally
        {
            await DeleteAsync(scenario);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("before-evidence")]
    [InlineData("after-evidence")]
    [InlineData("before-confirm")]
    [InlineData("after-confirm")]
    public async Task VerifiedRefund_WithInterleavedPrintCaptureAndRelease_PreservesSharedCredit(string mode)
    {
        // Canonical 12500 top-up plus 7500 unrelated credit, two reserved prints.
        // No real printer, payment endpoint, or live data participates.
        var scenario = await SeedAsync(20_000);
        var command = Command(scenario);
        var fault = new RefundCommitFault(mode);
        var printSource = Guid.NewGuid();
        try
        {
            PrintReservationResult captureReservation;
            PrintReservationResult releaseReservation;
            using (var seed = _factory.Services.CreateScope())
            {
                var print = PrintService(seed.ServiceProvider);
                captureReservation = await print.ReserveAsync(Reserve(4_000));
                releaseReservation = await print.ReserveAsync(Reserve(2_000));
            }

            var captureCommand = new CapturePrintReservationCommand(
                captureReservation.Id, printSource, Guid.NewGuid());
            var releaseCommand = new ReleasePrintReservationCommand(
                releaseReservation.Id, printSource, Guid.NewGuid());
            var interleaved = false;
            using var bank = new SyntheticSignedRefundGateway(scenario.PayId, null, TestTime,
                fault.Arm, beforeRefundResponse: async ct =>
                {
                    // The refund attempt and hold have committed, but no direct
                    // refund response has reached the application yet. Print uses
                    // the independent, non-fault-injected host and transactions.
                    using (var read = _factory.Services.CreateScope())
                    {
                        var services = read.ServiceProvider;
                        var returned = Assert.IsType<SettlementReturn>(await services
                            .GetRequiredService<ISettlementReturnRepository>().FindByRequestIdAsync(command.RequestId, ct));
                        Assert.Equal(SettlementReturnState.InProgress, returned.State);
                        var hold = Assert.IsType<CreditReturnHold>(await services
                            .GetRequiredService<ICreditReturnHoldRepository>().FindBySettlementReturnIdAsync(returned.Id, ct));
                        Assert.Equal(CreditReturnHoldState.Active, hold.State);
                        Assert.Equal(new Money(12_500), hold.Amount);
                        var account = Assert.IsType<CreditAccount>(await services
                            .GetRequiredService<ICreditAccountRepository>().FindByOwnerIdAsync(scenario.CustomerUserId, ct));
                        Assert.Equal(new Money(20_000), account.Balance);
                        Assert.Equal(new Money(1_500), await services.GetRequiredService<CreditAvailabilityService>()
                            .GetAvailableAsync(account, ct));
                    }

                    using (var printScope = _factory.Services.CreateScope())
                    {
                        var print = PrintService(printScope.ServiceProvider);
                        await Assert.ThrowsAsync<InsufficientAvailablePrintCreditException>(
                            () => print.ReserveAsync(Reserve(1_501), ct));
                        Assert.Equal(PrintReservationStatus.Captured, (await print.CaptureAsync(captureCommand, ct)).Status);
                        Assert.Equal(PrintReservationStatus.Released, (await print.ReleaseAsync(releaseCommand, ct)).Status);
                    }

                    interleaved = true;
                });
            using var hooked = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<FuaPayDbContext>(options => options.AddInterceptors(fault))));

            var completed = mode is "none" or "after-confirm";
            var hasEvidence = mode != "before-evidence";
            var expected = completed ? CardTopUpSettlementReturnOutcome.RefundCompleted :
                CardTopUpSettlementReturnOutcome.RequiresAttention;
            var first = await RunAsync(command, bank.Client, hooked,
                new CsobRefundExecution(bank.Client, hooked.Services.GetRequiredService<IServiceScopeFactory>()));
            Assert.True(interleaved, "The print operations must finish while the refund response is held.");
            Assert.Equal(expected, first.Outcome);
            Assert.Equal(mode == "none" ? 0 : 1, fault.Injections);
            Assert.Equal(1, bank.ReverseCalls);
            Assert.Equal(1, bank.RefundCalls);
            Assert.Equal(0, bank.StatusCalls);

            var beforeReplay = await ReadStateAsync();
            using (var replayScope = _factory.Services.CreateScope())
            {
                var print = PrintService(replayScope.ServiceProvider);
                Assert.Equal(PrintReservationStatus.Captured, (await print.CaptureAsync(captureCommand)).Status);
                Assert.Equal(PrintReservationStatus.Released, (await print.ReleaseAsync(releaseCommand)).Status);
                await Assert.ThrowsAsync<InsufficientAvailablePrintCreditException>(
                    () => print.ReserveAsync(Reserve(3_501)));
            }

            var replay = await RunAsync(command, bank.Client, refundExecution:
                new CsobRefundExecution(bank.Client, _factory.Services.GetRequiredService<IServiceScopeFactory>()));
            Assert.Equal(expected, replay.Outcome);
            Assert.Equal(first.SettlementReturnId, replay.SettlementReturnId);
            Assert.Equal(1, bank.ReverseCalls);
            Assert.Equal(1, bank.RefundCalls);
            Assert.Equal(completed ? 0 : 1, bank.StatusCalls);
            Assert.Equal(beforeReplay, await ReadStateAsync());

            async Task<(Guid Debit, CsobRefundEvidence? Evidence)> ReadStateAsync()
            {
                using var scope = _factory.Services.CreateScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<FuaPayDbContext>();
                var account = Assert.IsType<CreditAccount>(await services.GetRequiredService<ICreditAccountRepository>()
                    .FindByOwnerIdAsync(scenario.CustomerUserId, CancellationToken.None));
                var returned = Assert.IsType<SettlementReturn>(await services.GetRequiredService<ISettlementReturnRepository>()
                    .FindByRequestIdAsync(command.RequestId));
                Assert.Equal(first.SettlementReturnId, returned.Id);
                Assert.Equal(completed ? SettlementReturnState.Completed : SettlementReturnState.RequiresAttention, returned.State);
                var hold = Assert.IsType<CreditReturnHold>(await services.GetRequiredService<ICreditReturnHoldRepository>()
                    .FindBySettlementReturnIdAsync(returned.Id));
                Assert.Equal(completed ? CreditReturnHoldState.Consumed : CreditReturnHoldState.Active, hold.State);
                Assert.Equal(new Money(12_500), hold.Amount);
                Assert.Equal(new Money(completed ? 3_500 : 16_000), account.Balance);
                Assert.Equal(new Money(3_500), await services.GetRequiredService<CreditAvailabilityService>()
                    .GetAvailableAsync(account));
                var prints = await db.PrintReservations.AsNoTracking().Where(row => row.CreditAccountId == scenario.AccountId)
                    .ToArrayAsync();
                Assert.Equal(2, prints.Length);
                var captured = Assert.Single(prints, row => row.Id == captureReservation.Id);
                var released = Assert.Single(prints, row => row.Id == releaseReservation.Id);
                Assert.Equal((int)PrintReservationStatus.Captured, captured.Status);
                Assert.Equal((int)PrintReservationStatus.Released, released.Status);
                Assert.Equal(printSource, captured.PrintSourceId);
                Assert.Equal(printSource, released.PrintSourceId);
                var debitId = Assert.IsType<Guid>(captured.DebitOperationId);
                Assert.Null(released.DebitOperationId);
                var debits = account.Movements.Where(item => item.Type == CreditMovementType.Debit).ToArray();
                Assert.Equal(completed ? 2 : 1, debits.Length);
                Assert.Equal(new Money(4_000), Assert.Single(debits, item => item.OperationId == debitId).Amount);
                if (completed)
                {
                    Assert.Equal(new Money(12_500), Assert.Single(debits, item => item.OperationId == returned.Id).Amount);
                }
                else
                {
                    Assert.DoesNotContain(debits, item => item.OperationId == returned.Id);
                }

                Assert.Equal(2, account.Movements.Count(item => item.Type == CreditMovementType.Credit));
                Assert.Equal(new Money(12_500), Assert.Single(account.Movements, item => item.OperationId == scenario.PaymentId).Amount);
                var attempts = await services.GetRequiredService<ISettlementReturnProviderAttemptRepository>()
                    .ListBySettlementReturnIdAsync(returned.Id);
                var attempt = Assert.Single(attempts, item => item.Operation == SettlementReturnProviderOperation.Refund);
                Assert.Equal(completed ? SettlementReturnProviderAttemptState.Confirmed : SettlementReturnProviderAttemptState.Uncertain, attempt.State);
                var evidence = await services.GetRequiredService<ICsobRefundEvidenceStore>().FindAsync(attempt.Id);
                if (hasEvidence)
                {
                    var recorded = Assert.IsType<CsobRefundEvidence>(evidence);
                    Assert.Equal(command.RequestId, recorded.RequestId);
                    Assert.Equal(scenario.PaymentId, recorded.OriginalPaymentId);
                    Assert.Equal(12_500, recorded.AmountMinorUnits);
                }
                else
                {
                    Assert.Null(evidence);
                }

                return (debitId, evidence);
            }
        }
        finally
        {
            try
            {
                using var scope = _factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM audit.events WHERE entity_type = 'print-reservation' AND entity_id IN
                        (SELECT id::text FROM credits.print_reservations WHERE credit_account_id = {scenario.AccountId});
                    DELETE FROM credits.print_reservations WHERE credit_account_id = {scenario.AccountId};
                    """);
            }
            finally
            {
                await DeleteAsync(scenario);
            }
        }

        ReservePrintCreditCommand Reserve(long amount) =>
            new(scenario.CustomerUserId, printSource, $"urn:uuid:{Guid.NewGuid():D}", new Money(amount), Guid.NewGuid());

        static PrintReservationService PrintService(IServiceProvider services) =>
            new(services.GetRequiredService<ICreditAccountRepository>(),
                services.GetRequiredService<IPrintReservationRepository>(),
                services.GetRequiredService<CreditAvailabilityService>(),
                services.GetRequiredService<IApplicationTransaction>(),
                services.GetRequiredService<IAuditTrail>(), new FixedTimeProvider(TestTime));
    }

    private async Task<CardTopUpSettlementReturnResult> RunAsync(
        CardTopUpSettlementReturnCommand command,
        ICsobGatewayClient gateway,
        WebApplicationFactory<Program>? host = null,
        ICsobRefundExecution? refundExecution = null)
    {
        using var scope = (host ?? _factory).Services.CreateScope();
        var services = scope.ServiceProvider;
        var returnRepository = services.GetRequiredService<
            ISettlementReturnRepository>();
        var attemptRepository = services.GetRequiredService<
            ISettlementReturnProviderAttemptRepository>();
        var paymentRepository = services.GetRequiredService<IPaymentRepository>();
        var timeProvider = new FixedTimeProvider(TestTime);
        var service = new CsobCardJobSettlementReturnService(
            services.GetRequiredService<IJobRepository>(),
            services.GetRequiredService<IJobPaymentCoordination>(),
            services.GetRequiredService<ICreditAccountRepository>(),
            services.GetRequiredService<ICreditReturnHoldRepository>(),
            services.GetRequiredService<CreditAvailabilityService>(),
            paymentRepository,
            returnRepository,
            attemptRepository,
            new SettlementReturnRegistrationService(returnRepository),
            new SettlementReturnProviderAttemptService(
                attemptRepository,
                returnRepository,
                paymentRepository,
                timeProvider),
            services.GetRequiredService<IApplicationTransaction>(),
            services.GetRequiredService<IAuditTrail>(),
            gateway,
            refundExecution ?? new SyntheticRefundExecution(gateway),
            timeProvider);
        return await ((ICardTopUpSettlementReturnService)service)
            .ReturnAsync(command);
    }

    private async Task<Scenario> SeedAsync(
        long creditMinorUnits,
        string? invalidProvenance = null)
    {
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var customerId = Guid.NewGuid();
        var payId = Guid.NewGuid().ToString("N")[..15];
        var payment = new Payment(
            Guid.NewGuid(),
            customerId,
            PaymentPurposeType.CreditTopUp,
            jobId: null,
            new Money(12_500),
            PaymentProvider.Csob,
            TestTime.AddMinutes(-10),
            Guid.NewGuid());
        payment.MarkPending(payId, TestTime.AddMinutes(-9));
        payment.Complete(TestTime.AddMinutes(-8));
        await services.GetRequiredService<IPaymentRepository>()
            .AddAsync(payment);

        var account = new CreditAccount(Guid.NewGuid(), customerId);
        var accounts = services.GetRequiredService<ICreditAccountRepository>();
        Guid? otherAccountId = null;
        switch (invalidProvenance)
        {
            case "wrong-owner":
                var otherAccount = new CreditAccount(Guid.NewGuid(), Guid.NewGuid());
                otherAccount.Credit(
                    payment.Id, payment.Amount, TestTime.AddMinutes(-7),
                    "Synthetic original credit of another owner");
                await accounts.AddAsync(otherAccount, CancellationToken.None);
                otherAccountId = otherAccount.Id;
                goto case "missing";
            case "wrong-type":
                account.Credit(
                    Guid.NewGuid(),
                    new Money(creditMinorUnits + payment.Amount.MinorUnits),
                    TestTime.AddMinutes(-8), "Synthetic independent credit");
                account.Debit(
                    payment.Id, payment.Amount, TestTime.AddMinutes(-7),
                    "Synthetic debit with payment operation identity");
                break;
            case "wrong-amount":
                account.Credit(
                    payment.Id, new Money(1_000), TestTime.AddMinutes(-8),
                    "Synthetic original credit with wrong amount");
                account.Credit(
                    Guid.NewGuid(), new Money(creditMinorUnits - 1_000),
                    TestTime.AddMinutes(-7), "Synthetic independent credit");
                break;
            case null:
                // A successfully settled top-up has its canonical original
                // credit. A low available balance is the result of spending,
                // not an incorrect original top-up amount.
                account.Credit(
                    payment.Id, payment.Amount, TestTime.AddMinutes(-8),
                    "Test CSOB top-up");
                if (creditMinorUnits < payment.Amount.MinorUnits)
                {
                    account.Debit(
                        Guid.NewGuid(),
                        new Money(payment.Amount.MinorUnits - creditMinorUnits),
                        TestTime.AddMinutes(-7), "Prior synthetic spend");
                }
                else if (creditMinorUnits > payment.Amount.MinorUnits)
                {
                    account.Credit(
                        Guid.NewGuid(),
                        new Money(creditMinorUnits - payment.Amount.MinorUnits),
                        TestTime.AddMinutes(-7), "Independent synthetic credit");
                }
                break;
            case "missing":
                account.Credit(
                    Guid.NewGuid(), new Money(creditMinorUnits),
                    TestTime.AddMinutes(-7), "Test CSOB top-up");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(invalidProvenance));
        }

        await accounts.AddAsync(account, CancellationToken.None);

        return new Scenario(
            payment.Id,
            customerId,
            account.Id,
            payId,
            otherAccountId);
    }

    private async Task DeleteAsync(Scenario scenario)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FuaPayDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM audit.events
            WHERE entity_type = 'settlement-return'
              AND entity_id IN
              (SELECT id::text FROM payments.settlement_returns
               WHERE original_payment_id = {scenario.PaymentId})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM payments.settlement_return_provider_attempts
            WHERE settlement_return_id IN
              (SELECT id FROM payments.settlement_returns
               WHERE original_payment_id = {scenario.PaymentId})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM credits.return_holds
            WHERE settlement_return_id IN
              (SELECT id FROM payments.settlement_returns
               WHERE original_payment_id = {scenario.PaymentId})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM payments.settlement_returns
            WHERE original_payment_id = {scenario.PaymentId}
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM credits.movements WHERE account_id = {scenario.AccountId};
            DELETE FROM credits.accounts WHERE id = {scenario.AccountId};
            DELETE FROM payments.payments WHERE id = {scenario.PaymentId};
            """);
        if (scenario.OtherAccountId is Guid otherAccountId)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM credits.movements WHERE account_id = {otherAccountId};
                DELETE FROM credits.accounts WHERE id = {otherAccountId};
                """);
        }
    }

    private static CardTopUpSettlementReturnCommand Command(Scenario scenario) =>
        new(
            Guid.NewGuid(),
            scenario.PaymentId,
            Guid.NewGuid(),
            "PostgreSQL CardTopUp full return");

    private sealed record Scenario(
        Guid PaymentId,
        Guid CustomerUserId,
        Guid AccountId,
        string PayId,
        Guid? OtherAccountId);

    private sealed record Captured<T>(
        bool Succeeded,
        T? Value,
        Exception? Error);

    private sealed class DirectGateway : GatewayBase
    {
        public override Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            ReverseCalls++;
            return Task.FromResult(new CsobPaymentReverseResult(
                payId, 0, "OK", 5, null));
        }
    }

    private sealed class AmbiguousGateway : GatewayBase
    {
        public override Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            ReverseCalls++;
            throw new HttpRequestException("simulated timeout");
        }
    }

    private sealed class StatusOnlyGateway : GatewayBase
    {
        public override Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            ReverseCalls++;
            throw new InvalidOperationException("Recovery must be status-only.");
        }

        public override Task<CsobPaymentStatusResult> GetStatusAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            StatusCalls++;
            return Task.FromResult(new CsobPaymentStatusResult(
                payId, 0, "OK", 5, null, null));
        }
    }

    private sealed class CoordinatedGateway : GatewayBase
    {
        private readonly TaskCompletionSource _statusObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            ReverseCalls++;
            await _statusObserved.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                cancellationToken);
            return new CsobPaymentReverseResult(payId, 0, "OK", 5, null);
        }

        public override Task<CsobPaymentStatusResult> GetStatusAsync(
            string payId,
            CancellationToken cancellationToken = default)
        {
            StatusCalls++;
            _statusObserved.TrySetResult();
            return Task.FromResult(new CsobPaymentStatusResult(
                payId, 0, "OK", 5, null, null));
        }
    }

    private abstract class GatewayBase : ICsobGatewayClient
    {
        public int ReverseCalls { get; protected set; }

        public int StatusCalls { get; protected set; }

        public abstract Task<CsobPaymentReverseResult> ReverseAsync(
            string payId,
            CancellationToken cancellationToken = default);

        public virtual Task<CsobPaymentStatusResult> GetStatusAsync(
            string payId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobEchoResult> EchoAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobEchoResult> EchoPostAsync(
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentInitResult> InitializeAsync(
            CsobPaymentInit payment,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CsobPaymentRefundResult> RefundAsync(
            string payId,
            long? amountMinorUnits = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
