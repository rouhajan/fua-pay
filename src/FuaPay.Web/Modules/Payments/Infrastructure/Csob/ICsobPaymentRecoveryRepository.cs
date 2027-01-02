using FuaPay.Web.Modules.Payments.Domain;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

public interface ICsobPaymentRecoveryRepository
{
    Task<CsobBrowserReturnObservation?> ScheduleFromReturnAsync(
        CsobVerifiedPaymentReturn verifiedReturn,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default);

    Task<int> ScheduleLongOpenPaymentsAsync(
        DateTimeOffset pendingBefore,
        DateTimeOffset scheduledAt,
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> RegisterStaleInProgressAsync(
        DateTimeOffset staleBefore,
        DateTimeOffset observedAt,
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> ScheduleRecoverableUncertainAsync(
        DateTimeOffset scheduledAt,
        int limit,
        CancellationToken cancellationToken = default);

    Task<int> RegisterUnrecoverableUncertainAsync(
        DateTimeOffset observedAt,
        int limit,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CsobPaymentRecoveryClaim>> ClaimDueAsync(
        DateTimeOffset now,
        TimeSpan leaseDuration,
        int limit,
        CancellationToken cancellationToken = default);

    Task<bool> RescheduleAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string? error,
        CancellationToken cancellationToken = default);

    async Task<PaymentReconciliationState?> RescheduleClaimAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string? error,
        CancellationToken cancellationToken = default) =>
        await RescheduleAsync(claim, attemptedAt, nextAttemptAt, gatewayPaymentStatus, resultCode, error, cancellationToken)
            ? PaymentReconciliationState.Scheduled
            : null;

    Task<bool> MarkRequiresAttentionAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string error,
        CancellationToken cancellationToken = default);

    Task<bool> MarkCompletedAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int gatewayPaymentStatus,
        int resultCode,
        CancellationToken cancellationToken = default);

    async Task<CsobPaymentRecoveryCompletion> CompleteClaimAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int gatewayPaymentStatus,
        int resultCode,
        CancellationToken cancellationToken = default) =>
        await MarkCompletedAsync(
            claim,
            attemptedAt,
            gatewayPaymentStatus,
            resultCode,
            cancellationToken)
            ? CsobPaymentRecoveryCompletion.Completed
            : CsobPaymentRecoveryCompletion.ClaimLost;
}

public interface ICsobVerifiedReturnEvidenceReader
{
    Task<CsobVerifiedReturnEvidence?> FindVerifiedExpiryAsync(
        Guid paymentId,
        string providerReference,
        CancellationToken cancellationToken = default);
}

public interface ICsobExpiryCorrectionGuard
{
    Task<bool> IsFinanciallyUntouchedAsync(
        Guid paymentId,
        Guid? jobId,
        CancellationToken cancellationToken = default);
}

public sealed record CsobBrowserReturnObservation(
    Guid PaymentId,
    bool IsFirstObservation,
    bool IsFirstVerifiedExpiryObservation);

public sealed record CsobPaymentRecoveryClaim(
    Guid PaymentId,
    string ProviderReference,
    int AttemptCount,
    Guid LeaseToken,
    DateTimeOffset? VerifiedExpiryObservedAt = null,
    long Version = 0)
{
    internal TimeProvider? DecisionClock { get; init; }
}

public enum CsobPaymentRecoveryCompletion
{
    ClaimLost = 0,
    Completed = 1,
    RescheduledForNewEvidence = 2,
    RequiresAttention = 3
}
