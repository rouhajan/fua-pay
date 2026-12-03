using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class EfCsobPaymentMutationFence(
    FuaPayDbContext db,
    EfCsobPaidEvidenceStore evidence) : ICsobPaymentMutationFence
{
    public async Task<bool> LockCreatedBindingAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        RequireTransaction();
        // Restrict the lock to an actually Created row. PostgreSQL rechecks the
        // predicate after a concurrent web commit. No Payment lock then precedes
        // a recovery lock for an initialized payment.
        var payments = await db.Payments.FromSqlInterpolated(
            $"""
            SELECT * FROM payments.payments
            WHERE id = {paymentId} AND status = {(int)PaymentStatus.Created}
            FOR NO KEY UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
        if (payments.Count == 0)
        {
            return false;
        }

        var initiations = await db.PaymentInitiations.FromSqlInterpolated(
            $"""
            SELECT * FROM payments.payment_initiations WHERE payment_id = {paymentId}
            FOR NO KEY UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
        return initiations.Count == 1;
    }

    public async Task<CsobLockedClaim?> LockAsync(
        CsobPaymentRecoveryClaim claim,
        CsobVerifiedStatusObservation observation,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        RequireTransaction();

        var row = await evidence.LockRecoveryAsync(claim.PaymentId, claim.ProviderReference, cancellationToken);
        if (!string.Equals(observation.ProviderReference, claim.ProviderReference, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The verified CSOB observation does not match the claim.");
        }

        var stored = EfCsobPaidEvidenceStore.Read(row)?.FirstEvidence;
        var paidObservation = observation.GetPaidEvidence() is not null;
        if (row.PaidEvidenceConflictReason.HasValue)
        {
            return null;
        }

        if (!paidObservation && stored is not null)
        {
            // An already verified contradiction is evidence, not permission to
            // change a payment or the queue. Persist it even when this token lost.
            var sameAuthority = stored.Observation.GatewayIdentity == observation.GatewayIdentity &&
                stored.Observation.GatewayKeyFingerprint == observation.GatewayKeyFingerprint;
            var detectedAt = clock.GetUtcNow();
            var conflict = sameAuthority
                ? new CsobPaidEvidenceConflict(
                    CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus,
                    detectedAt,
                    observation.ResultCode,
                    observation.PaymentStatus)
                : new CsobPaidEvidenceConflict(CsobPaidEvidenceConflictReason.GatewayAuthorityChanged, detectedAt);
            await evidence.RecordConflictUnderLockAsync(row, conflict, cancellationToken);
            return null;
        }

        if (row.State != (int)PaymentReconciliationState.Leased ||
            row.LeaseToken != claim.LeaseToken ||
            row.LeaseExpiresAt is not { } expiresAt ||
            row.Version < claim.Version)
        {
            throw new CsobRecoveryClaimExpiredException();
        }

        var locked = new CsobLockedClaim(expiresAt, observation.VerifiedAt, clock);
        locked.RequireCurrent();
        if (!paidObservation)
        {
            return locked;
        }

        if (stored is null ||
            stored.Observation.GatewayIdentity != observation.GatewayIdentity ||
            stored.Observation.GatewayKeyFingerprint != observation.GatewayKeyFingerprint)
        {
            return null;
        }

        if (row.VerifiedExpiryObservedAt.HasValue)
        {
            await evidence.RecordConflictUnderLockAsync(
                row,
                new CsobPaidEvidenceConflict(
                    CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus, clock.GetUtcNow(), 130, 6),
                cancellationToken);
            return null;
        }

        var current = await (
            from payment in db.Payments.AsNoTracking()
            join initiation in db.PaymentInitiations.AsNoTracking() on payment.Id equals initiation.PaymentId
            where payment.Id == stored.PaymentId &&
                payment.Provider == (int)PaymentProvider.Csob &&
                payment.ProviderReference == observation.ProviderReference &&
                (payment.Status == (int)PaymentStatus.Pending || payment.Status == (int)PaymentStatus.Succeeded) &&
                payment.AmountMinorUnits == stored.ExpectedAmount.MinorUnits &&
                payment.PurposeType == (int)stored.Purpose &&
                initiation.Provider == (int)PaymentProvider.Csob &&
                initiation.State == (int)PaymentInitiationState.Initialized &&
                initiation.CorrelationId == stored.InitiationCorrelationId &&
                initiation.OrderNumber == stored.OrderNumber
            select payment.Id).AnyAsync(cancellationToken);

        locked.RequireCurrent();
        if (current)
        {
            return locked;
        }

        await evidence.RecordConflictUnderLockAsync(
            row,
            new CsobPaidEvidenceConflict(CsobPaidEvidenceConflictReason.LocalBindingChanged, clock.GetUtcNow()),
            cancellationToken);
        locked.RequireCurrent();
        return null;
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("A CSOB mutation fence requires a database transaction.");
        }
    }
}
