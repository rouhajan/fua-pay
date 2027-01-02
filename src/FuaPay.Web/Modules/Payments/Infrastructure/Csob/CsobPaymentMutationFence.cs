using FuaPay.Web.Modules.Payments.Application;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

internal interface ICsobVerifiedStatusClient
{
    Task<CsobVerifiedStatusObservation> GetVerifiedStatusAsync(string payId, CancellationToken cancellationToken);
}

internal interface ICsobPaymentMutationFence
{
    Task<bool> LockCreatedBindingAsync(Guid paymentId, CancellationToken cancellationToken);

    // Returns null when a durable conflict prevents the mutation. The caller must
    // return normally from the transaction so a newly recorded conflict commits.
    Task<CsobLockedClaim?> LockAsync(
        CsobPaymentRecoveryClaim claim,
        CsobVerifiedStatusObservation observation,
        TimeProvider clock,
        CancellationToken cancellationToken);
}

internal sealed class CsobLockedClaim(
    DateTimeOffset expiresAt,
    DateTimeOffset verifiedAt,
    TimeProvider clock)
{
    internal static readonly TimeSpan MaximumDecisionAge = TimeSpan.FromSeconds(30);

    public void RequireCurrent()
    {
        var now = clock.GetUtcNow();
        if (now >= expiresAt)
        {
            throw new CsobRecoveryClaimExpiredException();
        }

        if (now < verifiedAt || now - verifiedAt >= MaximumDecisionAge)
        {
            throw new CsobVerifiedStatusExpiredException();
        }
    }

    public CancellationTokenSource CreateMutationDeadline(CancellationToken cancellationToken)
    {
        var remaining = Remaining();
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (remaining <= TimeSpan.Zero)
        {
            timeout.Cancel();
        }
        else
        {
            timeout.CancelAfter(remaining);
        }

        return timeout;
    }

    public TimeSpan Remaining()
    {
        RequireCurrent();
        var latest = expiresAt < verifiedAt + MaximumDecisionAge ? expiresAt : verifiedAt + MaximumDecisionAge;
        var duration = latest - clock.GetUtcNow();
        return duration > TimeSpan.Zero ? duration : TimeSpan.Zero;
    }
}

internal interface ICsobClaimedPaymentSettlement
{
    // Null signals a durable evidence conflict. This path owns its transaction.
    Task<bool?> CompleteAsync(
        VerifiedPaymentConfirmation confirmation,
        CsobPaymentRecoveryClaim claim,
        CsobVerifiedStatusObservation observation,
        ICsobPaymentMutationFence fence,
        TimeProvider clock,
        CancellationToken cancellationToken);
}

internal sealed class CsobRecoveryClaimExpiredException : Exception;
internal sealed class CsobVerifiedStatusExpiredException : Exception;

internal interface ICsobPaymentCommitReader
{
    Task<CsobPaidEvidenceState?> ReadEvidenceAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken);

    Task<CsobSettlementCommitState> ReadSettlementAsync(CsobPaymentRecoveryClaim claim, CancellationToken cancellationToken);
}

internal enum CsobSettlementCommitState
{
    Indeterminate,
    RolledBack,
    Committed
}
