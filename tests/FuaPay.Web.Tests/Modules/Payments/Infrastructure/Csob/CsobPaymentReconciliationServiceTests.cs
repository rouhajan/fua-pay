using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

namespace FuaPay.Web.Tests.Modules.Payments.Infrastructure.Csob;

public sealed class CsobPaymentReconciliationServiceTests
{
    private static readonly DateTimeOffset CreatedAt =
        new(2026, 8, 14, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ReconciledAt =
        CreatedAt.AddMinutes(5);

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task ReconcileAsync_PaidStatus_UsesSettlementBoundary(
        int gatewayPaymentStatus)
    {
        var payment = CreatePendingPayment();
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            payment,
            GatewayStatus(gatewayPaymentStatus),
            settlement);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(payment.Id, result.PaymentId);
        Assert.Equal(PaymentStatus.Succeeded, result.PaymentStatus);
        Assert.Equal(gatewayPaymentStatus, result.GatewayPaymentStatus);
        Assert.True(result.StateChanged);

        var confirmation = Assert.IsType<VerifiedPaymentConfirmation>(
            settlement.Confirmation);
        Assert.Equal(PaymentProvider.Csob, confirmation.Provider);
        Assert.Equal(
            payment.ProviderReference,
            confirmation.ProviderReference);
        Assert.Equal(payment.Amount, confirmation.Amount);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task ReconcileAsync_AlreadySucceededPaidStatus_HasNoSecondEffect(
        int gatewayPaymentStatus)
    {
        var payment = CreatePendingPayment();
        payment.Complete(ReconciledAt.AddSeconds(-1));
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: false);
        var service = CreateService(
            repository,
            GatewayStatus(gatewayPaymentStatus),
            settlement);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Succeeded, result.PaymentStatus);
        Assert.Equal(gatewayPaymentStatus, result.GatewayPaymentStatus);
        Assert.False(result.StateChanged);
        Assert.Equal(0, repository.SaveCalls);
        Assert.NotNull(settlement.Confirmation);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ReconcileAsync_NonTerminalStatus_LeavesPaymentPending(
        int gatewayPaymentStatus)
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            repository,
            GatewayStatus(gatewayPaymentStatus),
            settlement);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Pending, result.PaymentStatus);
        Assert.False(result.StateChanged);
        Assert.Equal(0, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
    }

    [Fact]
    public async Task ReconcileAsync_CancelledStatus_CancelsPendingPayment()
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            repository,
            GatewayStatus(3),
            new RecordingSettlementService(changed: true),
            audit);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Cancelled, payment.Status);
        Assert.Equal(PaymentStatus.Cancelled, result.PaymentStatus);
        Assert.True(result.StateChanged);
        Assert.Equal(1, repository.SaveCalls);
        Assert.Equal("payment.cancelled", Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task ReconcileAsync_StatusZeroSixWithoutVerifiedExpiryReturn_FailsPayment()
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            repository,
            GatewayStatus(6),
            new RecordingSettlementService(changed: true),
            audit);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(PaymentStatus.Failed, result.PaymentStatus);
        Assert.Equal(
            PaymentFailureProvenance.CsobResult0Status6,
            payment.FailureProvenance);
        Assert.Equal(0, result.GatewayResultCode);
        Assert.True(result.StateChanged);
        Assert.Equal(1, repository.SaveCalls);
        Assert.Equal("payment.failed", Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task ReconcileAsync_EligibleStatus6FailureWithPriorEvidence_IsCorrectedToExpired()
    {
        var payment = CreatePendingPayment();
        payment.FailFromCsobResult0Status6(
            "status 6",
            ReconciledAt.AddSeconds(-1));
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var correctionGuard = new StubExpiryCorrectionGuard();
        var service = CreateService(
            repository,
            GatewayStatus(6),
            settlement,
            returnEvidence: VerifiedExpiryEvidence(),
            expiryCorrectionGuard: correctionGuard);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Expired, result.PaymentStatus);
        Assert.True(result.StateChanged);
        Assert.Null(payment.FailureReason);
        Assert.Null(payment.FailureProvenance);
        Assert.Equal(1, correctionGuard.CallCount);
        Assert.Null(settlement.Confirmation);
    }

    [Fact]
    public async Task ReconcileAsync_UnrelatedFailureWithExpiryEvidence_IsNeverCorrected()
    {
        var payment = CreatePendingPayment();
        payment.Fail("unrelated", ReconciledAt.AddSeconds(-1));
        var repository = new StubPaymentRepository(payment);
        var service = CreateService(
            repository,
            GatewayStatus(6),
            new RecordingSettlementService(changed: true),
            returnEvidence: VerifiedExpiryEvidence());

        await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
    }

    [Theory]
    [InlineData(PaymentStatus.Succeeded)]
    [InlineData(PaymentStatus.Cancelled)]
    public async Task ReconcileAsync_OtherTerminalStateWithExpiryEvidence_IsNeverCorrected(
        PaymentStatus terminalStatus)
    {
        var payment = CreatePendingPayment();
        if (terminalStatus == PaymentStatus.Succeeded)
        {
            payment.Complete(ReconciledAt.AddSeconds(-1));
        }
        else
        {
            payment.Cancel(ReconciledAt.AddSeconds(-1));
        }

        var repository = new StubPaymentRepository(payment);
        var service = CreateService(
            repository,
            GatewayStatus(6),
            new RecordingSettlementService(changed: true),
            returnEvidence: VerifiedExpiryEvidence());

        await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(terminalStatus, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
    }

    [Fact]
    public async Task ReconcileAsync_EligibleFailureWithFinancialEffect_IsNeverCorrected()
    {
        var payment = CreatePendingPayment();
        payment.FailFromCsobResult0Status6(
            "status 6",
            ReconciledAt.AddSeconds(-1));
        var repository = new StubPaymentRepository(payment);
        var service = CreateService(
            repository,
            GatewayStatus(6),
            new RecordingSettlementService(changed: true),
            returnEvidence: VerifiedExpiryEvidence(),
            expiryCorrectionGuard: new StubExpiryCorrectionGuard(
                financiallyUntouched: false));

        await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
    }

    [Fact]
    public async Task ReconcileAsync_StatusZeroSixWithVerifiedExpiryReturn_ExpiresWithoutSettlement()
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            repository,
            GatewayStatus(6),
            settlement,
            audit,
            returnEvidence: VerifiedExpiryEvidence());

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Expired, payment.Status);
        Assert.Equal(PaymentStatus.Expired, result.PaymentStatus);
        Assert.Equal(0, result.GatewayResultCode);
        Assert.True(result.StateChanged);
        Assert.Equal(1, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
        Assert.Equal("payment.expired", Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task ReconcileAsync_ExpiredStatus_ExpiresPendingPaymentWithoutSettlement()
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            repository,
            GatewayStatus(6, resultCode: 130),
            settlement,
            audit);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Expired, payment.Status);
        Assert.Equal(PaymentStatus.Expired, result.PaymentStatus);
        Assert.Equal(6, result.GatewayPaymentStatus);
        Assert.Equal(130, result.GatewayResultCode);
        Assert.True(result.StateChanged);
        Assert.Equal(1, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
        Assert.Equal("payment.expired", Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task ReconcileAsync_ReplayedExpiry_IsIdempotent()
    {
        var payment = CreatePendingPayment();
        payment.Expire(ReconciledAt);
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            repository,
            GatewayStatus(6, resultCode: 130),
            settlement);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Expired, result.PaymentStatus);
        Assert.Equal(130, result.GatewayResultCode);
        Assert.False(result.StateChanged);
        Assert.Equal(0, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
    }

    [Fact]
    public async Task ReconcileAsync_NonZeroResultCode_DoesNotMutatePayment()
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            repository,
            GatewayStatus(2, resultCode: 140),
            settlement);

        var exception = await Assert.ThrowsAsync<
            CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(140, exception.ResultCode);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
    }

    [Theory]
    [InlineData(130, 2)]
    [InlineData(130, 7)]
    [InlineData(140, 6)]
    [InlineData(900, 6)]
    public async Task ReconcileAsync_UnexpectedNonZeroCombination_FailsClosed(
        int resultCode,
        int gatewayPaymentStatus)
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            repository,
            GatewayStatus(gatewayPaymentStatus, resultCode),
            settlement);

        var exception = await Assert.ThrowsAsync<
            CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(resultCode, exception.ResultCode);
        Assert.Equal(gatewayPaymentStatus, exception.GatewayPaymentStatus);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(99)]
    public async Task ReconcileAsync_UnsupportedLifecycleStatus_DoesNotMutatePayment(
        int gatewayPaymentStatus)
    {
        var payment = CreatePendingPayment();
        var repository = new StubPaymentRepository(payment);
        var settlement = new RecordingSettlementService(changed: true);
        var service = CreateService(
            repository,
            GatewayStatus(gatewayPaymentStatus),
            settlement);

        var exception =
            await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
                () => service.ReconcileAsync(
                    new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(
            gatewayPaymentStatus,
            exception.GatewayPaymentStatus);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(0, repository.SaveCalls);
        Assert.Null(settlement.Confirmation);
    }

    [Fact]
    public async Task ReconcileAsync_UnknownLocalPayId_DoesNotCallGateway()
    {
        var gateway = new StubCsobGatewayClient(GatewayStatus(8));
        var service = new CsobPaymentReconciliationService(
            gateway,
            new TestEvidenceGuard(), new TestEvidenceGuard(), new TestEvidenceGuard(),
            new StubPaymentRepository(payment: null),
            new StubPaymentInitiationRepository(initiation: null),
            new StubReturnEvidenceReader(evidence: null),
            new StubExpiryCorrectionGuard(),
            new RecordingSettlementService(changed: true),
            new ImmediateTransaction(),
            new FixedTimeProvider(ReconciledAt),
            NullAuditTrail.Instance);

        await Assert.ThrowsAsync<PaymentProviderReferenceNotFoundException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(Guid.NewGuid(), "unknown-pay-id", 0, Guid.NewGuid())));

        Assert.Equal(0, gateway.StatusCalls);
    }

    [Fact]
    public async Task ReconcileAsync_MismatchedProviderReference_DoesNotCallGateway()
    {
        var payment = CreatePendingPayment();
        var gateway = new StubCsobGatewayClient(
            GatewayStatus(6, resultCode: 130));
        var service = new CsobPaymentReconciliationService(
            gateway,
            new TestEvidenceGuard(), new TestEvidenceGuard(), new TestEvidenceGuard(),
            new StubPaymentRepository(payment),
            new StubPaymentInitiationRepository(initiation: null),
            new StubReturnEvidenceReader(evidence: null),
            new StubExpiryCorrectionGuard(),
            new RecordingSettlementService(changed: true),
            new ImmediateTransaction(),
            new FixedTimeProvider(ReconciledAt),
            NullAuditTrail.Instance);

        await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, "other-pay-id", 0, Guid.NewGuid())));

        Assert.Equal(0, gateway.StatusCalls);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
    }

    [Fact]
    public async Task ReconcileAsync_ReplayedCancellation_IsIdempotent()
    {
        var payment = CreatePendingPayment();
        payment.Cancel(ReconciledAt);
        var repository = new StubPaymentRepository(payment);
        var service = CreateService(
            repository,
            GatewayStatus(3),
            new RecordingSettlementService(changed: true));

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, payment.ProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Cancelled, result.PaymentStatus);
        Assert.False(result.StateChanged);
        Assert.Equal(0, repository.SaveCalls);
    }

    [Fact]
    public async Task ReconcileAsync_UncertainCandidate_StatusOneInitializesAfterProbe()
    {
        var payment = CreateCreatedPayment();
        var initiation = CreateUncertainInitiation(payment);
        var paymentRepository = new StubPaymentRepository(payment);
        var initiationRepository =
            new StubPaymentInitiationRepository(initiation);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            paymentRepository,
            GatewayStatus(1),
            new RecordingSettlementService(changed: true),
            audit,
            initiationRepository);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, initiation.ObservedProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Pending, result.PaymentStatus);
        Assert.True(result.StateChanged);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(
            PaymentInitiationState.Initialized,
            initiation.State);
        Assert.Equal(1, paymentRepository.SaveCalls);
        Assert.Equal(1, initiationRepository.SaveCalls);
        Assert.Equal(
            "payment.provider-initiation.status-verified",
            Assert.Single(audit.Entries).Action);
    }

    [Fact]
    public async Task ReconcileAsync_UncertainCandidate_AuthoritativeExpiryClosesWithoutSettlement()
    {
        var payment = CreateCreatedPayment();
        var initiation = CreateUncertainInitiation(payment);
        var paymentRepository = new StubPaymentRepository(payment);
        var initiationRepository =
            new StubPaymentInitiationRepository(initiation);
        var settlement = new RecordingSettlementService(changed: true);
        var audit = new RecordingAuditTrail();
        var service = CreateService(
            paymentRepository,
            GatewayStatus(6, resultCode: 130),
            settlement,
            audit,
            initiationRepository);

        var result = await service.ReconcileAsync(
            new CsobPaymentRecoveryClaim(payment.Id, initiation.ObservedProviderReference!, 0, Guid.NewGuid()));

        Assert.Equal(PaymentStatus.Expired, payment.Status);
        Assert.Equal("pay1234567890", payment.ProviderReference);
        Assert.Equal(
            PaymentInitiationState.Initialized,
            initiation.State);
        Assert.Equal(PaymentStatus.Expired, result.PaymentStatus);
        Assert.Equal(130, result.GatewayResultCode);
        Assert.True(result.StateChanged);
        Assert.Equal(1, paymentRepository.SaveCalls);
        Assert.Equal(1, initiationRepository.SaveCalls);
        Assert.Null(settlement.Confirmation);
        Assert.Equal(
            [
                "payment.provider-initiation.expiry-verified",
                "payment.expired"
            ],
            audit.Entries.Select(entry => entry.Action).ToArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(99)]
    public async Task ReconcileAsync_UncertainCandidate_NonPreProcessStatusFailsClosed(
        int gatewayPaymentStatus)
    {
        var payment = CreateCreatedPayment();
        var initiation = CreateUncertainInitiation(payment);
        var paymentRepository = new StubPaymentRepository(payment);
        var initiationRepository =
            new StubPaymentInitiationRepository(initiation);
        var service = CreateService(
            paymentRepository,
            GatewayStatus(gatewayPaymentStatus),
            new RecordingSettlementService(changed: true),
            initiationRepository: initiationRepository);

        await Assert.ThrowsAsync<CsobPaymentRequiresAttentionException>(
            () => service.ReconcileAsync(
                new CsobPaymentRecoveryClaim(payment.Id, initiation.ObservedProviderReference!, 0, Guid.NewGuid())));

        Assert.Equal(PaymentStatus.Created, payment.Status);
        Assert.Equal(PaymentInitiationState.Uncertain, initiation.State);
        Assert.Equal(0, paymentRepository.SaveCalls);
        Assert.Equal(0, initiationRepository.SaveCalls);
    }

    private static CsobPaymentReconciliationService CreateService(
        Payment payment,
        CsobPaymentStatusResult status,
        ICsobClaimedPaymentSettlement settlementService)
    {
        return CreateService(
            new StubPaymentRepository(payment),
            status,
            settlementService);
    }

    private static CsobPaymentReconciliationService CreateService(
        StubPaymentRepository repository,
        CsobPaymentStatusResult status,
        ICsobClaimedPaymentSettlement settlementService,
        IAuditTrail? auditTrail = null,
        IPaymentInitiationRepository? initiationRepository = null,
        CsobVerifiedReturnEvidence? returnEvidence = null,
        ICsobExpiryCorrectionGuard? expiryCorrectionGuard = null)
    {
        return new CsobPaymentReconciliationService(
            new StubCsobGatewayClient(status),
            new TestEvidenceGuard(), new TestEvidenceGuard(), new TestEvidenceGuard(),
            repository,
            initiationRepository ??
                new StubPaymentInitiationRepository(initiation: null),
            new StubReturnEvidenceReader(returnEvidence),
            expiryCorrectionGuard ?? new StubExpiryCorrectionGuard(),
            settlementService,
            new ImmediateTransaction(),
            new FixedTimeProvider(ReconciledAt),
            auditTrail ?? NullAuditTrail.Instance);
    }

    private static CsobPaymentStatusResult GatewayStatus(
        int paymentStatus,
        int resultCode = 0)
    {
        return new CsobPaymentStatusResult(
            "pay1234567890",
            resultCode,
            resultCode == 0 ? "OK" : "ERROR",
            paymentStatus,
            AuthCode: null,
            StatusDetail: null);
    }

    private static CsobVerifiedReturnEvidence VerifiedExpiryEvidence() =>
        new(
            "20260814100500",
            130,
            6,
            "pay1234567890|20260814100500|130|Session expired|6",
            "signature",
            ReconciledAt.AddSeconds(-1));

    private static Payment CreatePendingPayment()
    {
        var payment = CreateCreatedPayment();

        payment.MarkPending("pay1234567890", CreatedAt);
        return payment;
    }

    private static Payment CreateCreatedPayment()
    {
        return new Payment(
            Guid.NewGuid(),
            Guid.NewGuid(),
            PaymentPurposeType.CreditTopUp,
            jobId: null,
            new Money(25_000),
            PaymentProvider.Csob,
            CreatedAt,
            Guid.NewGuid());
    }

    private static PaymentInitiation CreateUncertainInitiation(
        Payment payment)
    {
        var initiation = new PaymentInitiation(
            payment.Id,
            PaymentProvider.Csob,
            8_900_000_001L,
            Guid.NewGuid(),
            CreatedAt);
        initiation.Begin(CreatedAt.AddSeconds(1));
        initiation.MarkUncertain(
            "candidate pending status verification",
            CreatedAt.AddSeconds(2),
            "pay1234567890",
            new Uri("https://example.test/process/pay1234567890"));
        return initiation;
    }

    private sealed class StubCsobGatewayClient(CsobPaymentStatusResult status) : ICsobVerifiedStatusClient
    {
        public int StatusCalls { get; private set; }

        public Task<CsobVerifiedStatusObservation> GetVerifiedStatusAsync(string payId, CancellationToken cancellationToken)
        {
            StatusCalls++;
            return Task.FromResult(new CsobVerifiedStatusObservation(
                payId, status.ResultCode, status.PaymentStatus, "20260804120000",
                ReconciledAt, ReconciledAt, ReconciledAt, new string('a', 64), new string('b', 64)));
        }
    }

    private sealed class TestEvidenceGuard : ICsobPaidEvidenceStore, ICsobPaymentMutationFence, ICsobPaymentCommitReader
    {
        public Task<CsobPaidEvidenceState> RecordAsync(Guid paymentId, CsobVerifiedPaidStatus observation, CancellationToken cancellationToken) =>
            Task.FromResult(new CsobPaidEvidenceState(new CsobPaidEvidence(
                paymentId, 1, Guid.NewGuid(), PaymentPurposeType.CreditTopUp, new Money(25_000), observation), null));

        public Task<CsobPaidEvidenceState?> FindAsync(Guid paymentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CsobPaidEvidenceState> RecordConflictAsync(Guid paymentId, string providerReference,
            CsobPaidEvidenceConflict conflict, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CsobPaidEvidenceState?> ReadEvidenceAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CsobSettlementCommitState> ReadSettlementAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken) =>
            Task.FromResult(CsobSettlementCommitState.Committed);

        public Task<bool> LockCreatedBindingAsync(Guid paymentId, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<CsobLockedClaim?> LockAsync(CsobPaymentRecoveryClaim claim, CsobVerifiedStatusObservation observation,
            TimeProvider clock, CancellationToken cancellationToken) =>
            Task.FromResult<CsobLockedClaim?>(new CsobLockedClaim(ReconciledAt.AddMinutes(1), observation.VerifiedAt, clock));
    }

    private sealed class StubPaymentRepository : IPaymentRepository
    {
        private readonly Payment? _payment;

        public StubPaymentRepository(Payment? payment)
        {
            _payment = payment;
        }

        public int SaveCalls { get; private set; }

        public Task<Payment?> FindByIdAsync(
            Guid paymentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Payment?>(
                _payment?.Id == paymentId ? _payment : null);

        public Task<Payment?> FindBlockingForJobAsync(
            Guid jobId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Payment?>(null);

        public Task<Payment?> FindByProviderReferenceAsync(
            PaymentProvider provider,
            string providerReference,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Payment?>(
                _payment is not null &&
                _payment.Provider == provider &&
                string.Equals(
                    _payment.ProviderReference,
                    providerReference.Trim(),
                    StringComparison.Ordinal)
                    ? _payment
                    : null);

        public Task<Payment?> FindByCreationRequestIdAsync(
            Guid creationRequestId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<Payment?>(null);

        public Task AddAsync(
            Payment payment,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task AddPreparedAsync(
            Payment payment,
            PaymentInitiation initiation,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SaveAsync(
            Payment payment,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubPaymentInitiationRepository :
        IPaymentInitiationRepository
    {
        private readonly PaymentInitiation? _initiation;

        public StubPaymentInitiationRepository(
            PaymentInitiation? initiation)
        {
            _initiation = initiation;
        }

        public int SaveCalls { get; private set; }

        public Task<PaymentInitiation?> FindByPaymentIdAsync(
            Guid paymentId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<PaymentInitiation?>(
                _initiation?.PaymentId == paymentId
                    ? _initiation
                    : null);

        public Task SaveAsync(
            PaymentInitiation initiation,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class StubReturnEvidenceReader :
        ICsobVerifiedReturnEvidenceReader
    {
        private readonly CsobVerifiedReturnEvidence? _evidence;

        public StubReturnEvidenceReader(
            CsobVerifiedReturnEvidence? evidence)
        {
            _evidence = evidence;
        }

        public Task<CsobVerifiedReturnEvidence?> FindVerifiedExpiryAsync(
            Guid paymentId,
            string providerReference,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_evidence);
    }

    private sealed class StubExpiryCorrectionGuard :
        ICsobExpiryCorrectionGuard
    {
        private readonly bool _financiallyUntouched;

        public StubExpiryCorrectionGuard(bool financiallyUntouched = true)
        {
            _financiallyUntouched = financiallyUntouched;
        }

        public int CallCount { get; private set; }

        public Task<bool> IsFinanciallyUntouchedAsync(
            Guid paymentId,
            Guid? jobId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_financiallyUntouched);
        }
    }

    private sealed class RecordingSettlementService :
        ICsobClaimedPaymentSettlement
    {
        private readonly bool _changed;

        public RecordingSettlementService(bool changed)
        {
            _changed = changed;
        }

        public VerifiedPaymentConfirmation? Confirmation
        {
            get;
            private set;
        }

        public Task<bool?> CompleteAsync(
            VerifiedPaymentConfirmation confirmation,
            CsobPaymentRecoveryClaim claim,
            CsobVerifiedStatusObservation observation,
            ICsobPaymentMutationFence fence,
            TimeProvider clock,
            CancellationToken cancellationToken)
        {
            Confirmation = confirmation;
            return Task.FromResult<bool?>(_changed);
        }
    }

    private sealed class ImmediateTransaction : IApplicationTransaction
    {
        public Task<T> ExecuteAsync<T>(
            Func<CancellationToken, Task<T>> operation,
            CancellationToken cancellationToken = default) =>
            operation(cancellationToken);

        public Task<T> ExecuteTopLevelAsync<T>(
            Func<CancellationToken, Task<T>> operation,
            CancellationToken cancellationToken = default) =>
            operation(cancellationToken);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class RecordingAuditTrail : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];

        public void Stage(AuditEntry entry)
        {
            Entries.Add(entry);
        }

        public Task WriteAsync(
            AuditEntry entry,
            CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }
}
