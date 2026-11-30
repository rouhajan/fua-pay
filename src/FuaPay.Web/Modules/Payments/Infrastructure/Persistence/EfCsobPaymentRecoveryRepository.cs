using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Jobs.Domain;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class EfCsobPaymentRecoveryRepository :
    ICsobPaymentRecoveryRepository,
    ICsobVerifiedReturnEvidenceReader,
    ICsobExpiryCorrectionGuard,
    IPaymentReconciliationQueries
{
    private const int MaximumErrorLength = 500;

    private readonly FuaPayDbContext _dbContext;
    private readonly IAuditTrail _auditTrail;

    public EfCsobPaymentRecoveryRepository(
        FuaPayDbContext dbContext,
        IAuditTrail auditTrail)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(auditTrail);
        _dbContext = dbContext;
        _auditTrail = auditTrail;
    }

    public async Task<CsobBrowserReturnObservation?> ScheduleFromReturnAsync(
        CsobVerifiedPaymentReturn verifiedReturn,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifiedReturn);

        var normalizedReference = CsobPayId.RequireCanonical(
            verifiedReturn.PayId,
            nameof(verifiedReturn));
        ValidateTimestamp(observedAt, nameof(observedAt));

        var expiryDttm = verifiedReturn.IsExpired
            ? verifiedReturn.Dttm
            : null;
        int? expiryResultCode = verifiedReturn.IsExpired
            ? verifiedReturn.ResultCode
            : null;
        int? expiryPaymentStatus = verifiedReturn.IsExpired
            ? verifiedReturn.PaymentStatus
            : null;
        var expiryTextToSign = verifiedReturn.IsExpired
            ? verifiedReturn.TextToSign
            : null;
        var expirySignature = verifiedReturn.IsExpired
            ? verifiedReturn.Signature
            : null;
        DateTimeOffset? expiryObservedAt = verifiedReturn.IsExpired
            ? observedAt
            : null;

        ValidateVerifiedExpiry(
            expiryDttm,
            expiryResultCode,
            expiryPaymentStatus,
            expiryTextToSign,
            expirySignature,
            expiryObservedAt);

        var payment = await _dbContext.Payments
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item =>
                    item.Provider == (int)PaymentProvider.Csob &&
                    item.ProviderReference == normalizedReference,
                cancellationToken);

        if (payment is null)
        {
            return null;
        }

        var acceptsVerifiedExpiryAfterFailure =
            verifiedReturn.IsExpired &&
            payment.Status == (int)PaymentStatus.Failed &&
            payment.FailureProvenance ==
                (int)PaymentFailureProvenance.CsobResult0Status6;

        if (
            payment.Status != (int)PaymentStatus.Pending &&
            !acceptsVerifiedExpiryAfterFailure)
        {
            return new CsobBrowserReturnObservation(
                payment.Id,
                IsFirstObservation: false,
                IsFirstVerifiedExpiryObservation: false);
        }

        var inserted = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO payments.csob_payment_reconciliation
            (
                payment_id,
                provider_reference,
                state,
                attempt_count,
                next_attempt_at,
                lease_token,
                lease_expires_at,
                last_attempt_at,
                last_browser_return_at,
                verified_expiry_return_dttm,
                verified_expiry_result_code,
                verified_expiry_payment_status,
                verified_expiry_text_to_sign,
                verified_expiry_signature,
                verified_expiry_observed_at,
                last_gateway_payment_status,
                last_result_code,
                last_error,
                created_at,
                updated_at,
                completed_at,
                version
            )
            VALUES
            (
                {payment.Id},
                {normalizedReference},
                {(int)PaymentReconciliationState.Scheduled},
                0,
                {observedAt},
                NULL,
                NULL,
                NULL,
                {observedAt},
                {expiryDttm},
                {expiryResultCode},
                {expiryPaymentStatus},
                {expiryTextToSign},
                {expirySignature},
                {expiryObservedAt},
                NULL,
                NULL,
                NULL,
                {observedAt},
                {observedAt},
                NULL,
                1
            )
            ON CONFLICT DO NOTHING;
            """,
            cancellationToken);

        var firstObservation = inserted == 1;
        var firstVerifiedExpiryObservation =
            firstObservation && verifiedReturn.IsExpired;

        if (!firstObservation)
        {
            var updated = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE payments.csob_payment_reconciliation
                SET
                    last_browser_return_at = {observedAt},
                    next_attempt_at = CASE
                        WHEN state = {(int)PaymentReconciliationState.Scheduled}
                            THEN LEAST(next_attempt_at, {observedAt})
                        ELSE next_attempt_at
                    END,
                    updated_at = GREATEST(updated_at, {observedAt}),
                    version = version + 1
                WHERE
                    payment_id = {payment.Id}
                    AND provider_reference = {normalizedReference}
                    AND last_browser_return_at IS NULL;
                """,
                cancellationToken);

            firstObservation = updated == 1;

            if (verifiedReturn.IsExpired)
            {
                var evidenceUpdated =
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE payments.csob_payment_reconciliation
                        SET
                            verified_expiry_return_dttm = {expiryDttm},
                            verified_expiry_result_code = {expiryResultCode},
                            verified_expiry_payment_status = {expiryPaymentStatus},
                            verified_expiry_text_to_sign = {expiryTextToSign},
                            verified_expiry_signature = {expirySignature},
                            verified_expiry_observed_at = {expiryObservedAt},
                            state = CASE
                                WHEN paid_evidence_conflict_reason IS NOT NULL THEN state
                                WHEN state IN
                                (
                                    {(int)PaymentReconciliationState.Completed},
                                    {(int)PaymentReconciliationState.RequiresAttention}
                                )
                                    THEN {(int)PaymentReconciliationState.Scheduled}
                                ELSE state
                            END,
                            next_attempt_at = CASE
                                WHEN paid_evidence_conflict_reason IS NOT NULL THEN next_attempt_at
                                WHEN state IN
                                (
                                    {(int)PaymentReconciliationState.Completed},
                                    {(int)PaymentReconciliationState.RequiresAttention}
                                )
                                    THEN {observedAt}
                                WHEN state = {(int)PaymentReconciliationState.Scheduled}
                                    THEN LEAST(next_attempt_at, {observedAt})
                                ELSE next_attempt_at
                            END,
                            completed_at = CASE
                                WHEN paid_evidence_conflict_reason IS NOT NULL THEN completed_at
                                WHEN state = {(int)PaymentReconciliationState.Completed}
                                    THEN NULL
                                ELSE completed_at
                            END,
                            last_error = CASE
                                WHEN paid_evidence_conflict_reason IS NOT NULL THEN last_error
                                WHEN state = {(int)PaymentReconciliationState.RequiresAttention}
                                    THEN NULL
                                ELSE last_error
                            END,
                            updated_at = GREATEST(updated_at, {observedAt}),
                            version = version + 1
                        WHERE
                            payment_id = {payment.Id}
                            AND provider_reference = {normalizedReference}
                            AND verified_expiry_return_dttm IS NULL;
                        """,
                        cancellationToken);

                firstVerifiedExpiryObservation = evidenceUpdated == 1;
            }
        }

        if (!firstObservation)
        {
            var persistedRelationship = await _dbContext.CsobPaymentRecoveries
                .AsNoTracking()
                .Where(item =>
                    item.PaymentId == payment.Id ||
                    item.ProviderReference == normalizedReference)
                .Select(item => new
                {
                    item.PaymentId,
                    item.ProviderReference
                })
                .Take(2)
                .ToArrayAsync(cancellationToken);

            if (
                persistedRelationship.Length != 1 ||
                persistedRelationship[0].PaymentId != payment.Id ||
                !string.Equals(
                    persistedRelationship[0].ProviderReference,
                    normalizedReference,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"CSOB reconciliation for payment '{payment.Id}' " +
                    $"and provider reference '{normalizedReference}' is inconsistent.");
            }
        }

        _dbContext.ChangeTracker.Clear();
        return new CsobBrowserReturnObservation(
            payment.Id,
            IsFirstObservation: firstObservation,
            IsFirstVerifiedExpiryObservation:
                firstVerifiedExpiryObservation);
    }

    public async Task<CsobVerifiedReturnEvidence?> FindVerifiedExpiryAsync(
        Guid paymentId,
        string providerReference,
        CancellationToken cancellationToken = default)
    {
        if (paymentId == Guid.Empty)
        {
            throw new ArgumentException(
                "ID platby nesmí být prázdné.",
                nameof(paymentId));
        }

        var normalizedReference = CsobPayId.RequireCanonical(
            providerReference,
            nameof(providerReference));

        return await _dbContext.CsobPaymentRecoveries
            .AsNoTracking()
            .Where(item =>
                item.PaymentId == paymentId &&
                item.ProviderReference == normalizedReference &&
                item.VerifiedExpiryReturnDttm != null)
            .Select(item => new CsobVerifiedReturnEvidence(
                item.VerifiedExpiryReturnDttm!,
                item.VerifiedExpiryResultCode!.Value,
                item.VerifiedExpiryPaymentStatus!.Value,
                item.VerifiedExpiryTextToSign!,
                item.VerifiedExpirySignature!,
                item.VerifiedExpiryObservedAt!.Value))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> IsFinanciallyUntouchedAsync(
        Guid paymentId,
        Guid? jobId,
        CancellationToken cancellationToken = default)
    {
        if (paymentId == Guid.Empty)
        {
            throw new ArgumentException(
                "ID platby nesmí být prázdné.",
                nameof(paymentId));
        }

        if (await _dbContext.CreditMovements
            .AsNoTracking()
            .AnyAsync(
                item => item.OperationId == paymentId,
                cancellationToken))
        {
            return false;
        }

        if (jobId.HasValue && !await _dbContext.Jobs
            .AsNoTracking()
            .AnyAsync(
                item =>
                    item.Id == jobId.Value &&
                    item.PaymentStatus == (int)JobPaymentStatus.Unpaid &&
                    item.SettlementType == null &&
                    item.SettlementReferenceId == null &&
                    item.SettledAt == null,
                cancellationToken))
        {
            return false;
        }

        return !await _dbContext.SettlementReturns
            .AsNoTracking()
            .AnyAsync(
                item => item.OriginalPaymentId == paymentId,
                cancellationToken);
    }

    public async Task<int> ScheduleLongOpenPaymentsAsync(
        DateTimeOffset pendingBefore,
        DateTimeOffset scheduledAt,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateTimestamp(pendingBefore, nameof(pendingBefore));
        ValidateTimestamp(scheduledAt, nameof(scheduledAt));
        ValidateLimit(limit);

        var inserted = await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO payments.csob_payment_reconciliation
            (
                payment_id,
                provider_reference,
                state,
                attempt_count,
                next_attempt_at,
                lease_token,
                lease_expires_at,
                last_attempt_at,
                last_browser_return_at,
                last_gateway_payment_status,
                last_result_code,
                last_error,
                created_at,
                updated_at,
                completed_at,
                version
            )
            SELECT
                p.id,
                p.provider_reference,
                {(int)PaymentReconciliationState.Scheduled},
                0,
                {scheduledAt},
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                {scheduledAt},
                {scheduledAt},
                NULL,
                1
            FROM payments.payments AS p
            WHERE
                p.provider = {(int)PaymentProvider.Csob}
                AND p.status = {(int)PaymentStatus.Pending}
                AND p.provider_reference IS NOT NULL
                AND p.updated_at <= {pendingBefore}
                AND NOT EXISTS
                (
                    SELECT 1
                    FROM payments.csob_payment_reconciliation AS r
                    WHERE r.payment_id = p.id
                )
            ORDER BY p.updated_at, p.id
            LIMIT {limit}
            ON CONFLICT (payment_id) DO NOTHING;
            """,
            cancellationToken);

        _dbContext.ChangeTracker.Clear();
        return inserted;
    }

    public Task<int> RegisterStaleInProgressAsync(
        DateTimeOffset staleBefore,
        DateTimeOffset observedAt,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateTimestamp(staleBefore, nameof(staleBefore));
        ValidateTimestamp(observedAt, nameof(observedAt));
        ValidateLimit(limit);

        const string staleReason =
            "Persistovaná ČSOB inicializace zůstala po crash window ve " +
            "stavu InProgress; automatický payment/init retry je zakázán.";

        return ExecuteAuditedBatchAsync(
            async ct =>
            {
                var stale = await _dbContext.PaymentInitiations
                    .FromSqlInterpolated(
                        $"""
                        SELECT i.*
                        FROM payments.payment_initiations AS i
                        INNER JOIN payments.payments AS p
                            ON p.id = i.payment_id
                        WHERE
                            i.provider = {(int)PaymentProvider.Csob}
                            AND i.state = {(int)PaymentInitiationState.InProgress}
                            AND i.updated_at <= {staleBefore}
                            AND p.provider = {(int)PaymentProvider.Csob}
                            AND p.status = {(int)PaymentStatus.Created}
                        ORDER BY i.updated_at, i.payment_id
                        LIMIT {limit}
                        FOR UPDATE OF i SKIP LOCKED
                        """)
                    .ToListAsync(ct);

                foreach (var initiation in stale)
                {
                    var transitionAt = Max(
                        initiation.UpdatedAt,
                        observedAt);
                    initiation.State = (int)PaymentInitiationState.Uncertain;
                    initiation.LastError = staleReason;
                    initiation.FinishedAt = transitionAt;
                    initiation.UpdatedAt = transitionAt;
                    initiation.Version = checked(initiation.Version + 1);

                    StageRecoveryAudit(
                        initiation.PaymentId,
                        "payment.provider-initiation.stale",
                        $"Stará InProgress inicializace platby " +
                        $"{initiation.PaymentId} byla fail-closed změněna " +
                        "na Uncertain; payment/init se nebude opakovat.",
                        observedAt);
                }

                return stale.Count;
            },
            cancellationToken);
    }

    public Task<int> ScheduleRecoverableUncertainAsync(
        DateTimeOffset scheduledAt,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateTimestamp(scheduledAt, nameof(scheduledAt));
        ValidateLimit(limit);

        return ExecuteAuditedBatchAsync(
            async ct =>
            {
                var scheduled = await _dbContext.Database
                    .SqlQuery<ScheduledRecovery>(
                        $"""
                        WITH candidates AS
                        (
                            SELECT
                                i.payment_id,
                                i.observed_provider_reference,
                                i.updated_at
                            FROM payments.payment_initiations AS i
                            INNER JOIN payments.payments AS p
                                ON p.id = i.payment_id
                            LEFT JOIN payments.csob_payment_reconciliation AS r
                                ON r.payment_id = i.payment_id
                            WHERE
                                i.provider = {(int)PaymentProvider.Csob}
                                AND i.state = {(int)PaymentInitiationState.Uncertain}
                                AND i.observed_provider_reference IS NOT NULL
                                AND p.provider = {(int)PaymentProvider.Csob}
                                AND p.status = {(int)PaymentStatus.Created}
                                AND
                                (
                                    r.payment_id IS NULL
                                    OR
                                    (
                                        r.state =
                                            {(int)PaymentReconciliationState.RequiresAttention}
                                        AND r.provider_reference IS NULL
                                    )
                                )
                            ORDER BY i.updated_at, i.payment_id
                            LIMIT {limit}
                            FOR UPDATE OF i SKIP LOCKED
                        ),
                        changed AS
                        (
                            INSERT INTO payments.csob_payment_reconciliation
                                AS recovery
                            (
                                payment_id,
                                provider_reference,
                                state,
                                attempt_count,
                                next_attempt_at,
                                lease_token,
                                lease_expires_at,
                                last_attempt_at,
                                last_browser_return_at,
                                last_gateway_payment_status,
                                last_result_code,
                                last_error,
                                created_at,
                                updated_at,
                                completed_at,
                                version
                            )
                            SELECT
                                candidate.payment_id,
                                candidate.observed_provider_reference,
                                {(int)PaymentReconciliationState.Scheduled},
                                0,
                                {scheduledAt},
                                NULL,
                                NULL,
                                NULL,
                                NULL,
                                NULL,
                                NULL,
                                NULL,
                                {scheduledAt},
                                {scheduledAt},
                                NULL,
                                1
                            FROM candidates AS candidate
                            ON CONFLICT (payment_id) DO UPDATE
                            SET
                                provider_reference =
                                    EXCLUDED.provider_reference,
                                state = EXCLUDED.state,
                                next_attempt_at =
                                    EXCLUDED.next_attempt_at,
                                last_error = NULL,
                                updated_at = GREATEST(
                                    recovery.updated_at,
                                    EXCLUDED.updated_at),
                                version =
                                    recovery.version + 1
                            WHERE
                                recovery.state =
                                    {(int)PaymentReconciliationState.RequiresAttention}
                                AND recovery.provider_reference IS NULL
                            RETURNING
                                payment_id AS "PaymentId",
                                provider_reference AS "ObservedProviderReference"
                        )
                        SELECT "PaymentId", "ObservedProviderReference"
                        FROM changed
                        """)
                    .ToListAsync(ct);

                foreach (var scheduledRecovery in scheduled)
                {
                    var reference = scheduledRecovery.ObservedProviderReference
                        ?? throw new InvalidDataException(
                            $"Nejasná inicializace '{scheduledRecovery.PaymentId}' nemá candidate payId.");
                    StageRecoveryAudit(
                        scheduledRecovery.PaymentId,
                        "payment.provider-initiation.verification-scheduled",
                        $"Candidate payId {reference} platby " +
                        $"{scheduledRecovery.PaymentId} byl zařazen do lease queue " +
                        "pro payment/status; stav platby zůstal Created.",
                        scheduledAt);
                }

                return scheduled.Count;
            },
            cancellationToken);
    }

    public Task<int> RegisterUnrecoverableUncertainAsync(
        DateTimeOffset observedAt,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateTimestamp(observedAt, nameof(observedAt));
        ValidateLimit(limit);

        const string attentionReason =
            "Inicializace ČSOB je nejasná a nemá bezpečně známé payId; " +
            "automatický payment/init retry je zakázán.";

        return ExecuteAuditedBatchAsync(
            async ct =>
            {
                var candidates = await _dbContext.PaymentInitiations
                    .FromSqlInterpolated(
                        $"""
                        SELECT i.*
                        FROM payments.payment_initiations AS i
                        INNER JOIN payments.payments AS p
                            ON p.id = i.payment_id
                        WHERE
                            p.provider = {(int)PaymentProvider.Csob}
                            AND p.status = {(int)PaymentStatus.Created}
                            AND i.provider = {(int)PaymentProvider.Csob}
                            AND i.state = {(int)PaymentInitiationState.Uncertain}
                            AND i.observed_provider_reference IS NULL
                            AND NOT EXISTS
                            (
                                SELECT 1
                                FROM payments.csob_payment_reconciliation AS r
                                WHERE r.payment_id = p.id
                            )
                        ORDER BY i.updated_at, i.payment_id
                        LIMIT {limit}
                        FOR UPDATE OF i SKIP LOCKED
                        """)
                    .AsNoTracking()
                    .ToListAsync(ct);

                foreach (var initiation in candidates)
                {
                    _dbContext.CsobPaymentRecoveries.Add(
                        CreateRecovery(
                            initiation.PaymentId,
                            providerReference: null,
                            PaymentReconciliationState.RequiresAttention,
                            observedAt,
                            attentionReason));
                    StageRecoveryAudit(
                        initiation.PaymentId,
                        "payment.provider-initiation.requires-attention",
                        $"Nejasná inicializace platby {initiation.PaymentId} " +
                        "nemá bezpečně známé payId a vyžaduje ruční zásah; " +
                        "payment/init se nebude opakovat.",
                        observedAt);
                }

                return candidates.Count;
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<CsobPaymentRecoveryClaim>> ClaimDueAsync(
        DateTimeOffset now,
        TimeSpan leaseDuration,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateTimestamp(now, nameof(now));
        ValidatePositiveDuration(leaseDuration, nameof(leaseDuration));
        ValidateLimit(limit);

        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(
                cancellationToken);

        var due = await _dbContext.CsobPaymentRecoveries
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM payments.csob_payment_reconciliation
                WHERE
                    (
                        state = {(int)PaymentReconciliationState.Scheduled}
                        OR state = {(int)PaymentReconciliationState.Leased}
                    )
                    AND next_attempt_at <= {now}
                    AND
                    (
                        lease_expires_at IS NULL
                        OR lease_expires_at <= {now}
                    )
                ORDER BY next_attempt_at, created_at, payment_id
                LIMIT {limit}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        var leaseExpiresAt = now + leaseDuration;
        var claims = new List<CsobPaymentRecoveryClaim>(due.Count);

        foreach (var entity in due)
        {
            var leaseToken = Guid.NewGuid();
            entity.State = (int)PaymentReconciliationState.Leased;
            entity.LeaseToken = leaseToken;
            entity.LeaseExpiresAt = leaseExpiresAt;
            entity.UpdatedAt = Max(entity.UpdatedAt, now);
            entity.Version = checked(entity.Version + 1);

            claims.Add(new CsobPaymentRecoveryClaim(
                entity.PaymentId,
                entity.ProviderReference
                    ?? throw new InvalidDataException(
                        $"Leased reconciliation '{entity.PaymentId}' nemá provider reference."),
                entity.AttemptCount,
                leaseToken,
                entity.VerifiedExpiryObservedAt,
                entity.Version));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();

        return claims;
    }

    public async Task<bool> RescheduleAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string? error,
        CancellationToken cancellationToken = default) =>
        await RescheduleClaimAsync(claim, attemptedAt, nextAttemptAt, gatewayPaymentStatus, resultCode, error, cancellationToken)
            is not null;

    public Task<PaymentReconciliationState?> RescheduleClaimAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string? error,
        CancellationToken cancellationToken = default)
    {
        if (nextAttemptAt < attemptedAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(nextAttemptAt),
                "Další pokus nesmí předcházet právě dokončenému pokusu.");
        }

        return TransitionClaimAsync(
            claim,
            PaymentReconciliationState.Scheduled,
            attemptedAt,
            nextAttemptAt,
            gatewayPaymentStatus,
            resultCode,
            error,
            completedAt: null,
            cancellationToken);
    }

    public async Task<bool> MarkRequiresAttentionAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string error,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            throw new ArgumentException(
                "Důvod ručního zásahu nesmí být prázdný.",
                nameof(error));
        }

        return await TransitionClaimAsync(
            claim,
            PaymentReconciliationState.RequiresAttention,
            attemptedAt,
            attemptedAt,
            gatewayPaymentStatus,
            resultCode,
            error,
            completedAt: null,
            cancellationToken) is not null;
    }

    public async Task<bool> MarkCompletedAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int gatewayPaymentStatus,
        int resultCode,
        CancellationToken cancellationToken = default) =>
        await CompleteClaimAsync(
            claim,
            attemptedAt,
            gatewayPaymentStatus,
            resultCode,
            cancellationToken) != CsobPaymentRecoveryCompletion.ClaimLost;

    public async Task<CsobPaymentRecoveryCompletion> CompleteClaimAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        int gatewayPaymentStatus,
        int resultCode,
        CancellationToken cancellationToken = default)
    {
        ValidateClaim(claim);
        ValidateTimestamp(attemptedAt, nameof(attemptedAt));

        var entity = await LockLiveClaimAsync(claim, attemptedAt, cancellationToken);

        if (entity is null)
        {
            return CsobPaymentRecoveryCompletion.ClaimLost;
        }

        var evidenceArrivedDuringClaim =
            entity.VerifiedExpiryObservedAt !=
                claim.VerifiedExpiryObservedAt;

        var conflict = entity.PaidEvidenceConflictReason.HasValue ||
            entity.PaidEvidenceVersion.HasValue && (resultCode != 0 || gatewayPaymentStatus is not (7 or 8));

        entity.State = conflict
            ? (int)PaymentReconciliationState.RequiresAttention
            : evidenceArrivedDuringClaim
                ? (int)PaymentReconciliationState.Scheduled
                : (int)PaymentReconciliationState.Completed;
        entity.AttemptCount = checked(entity.AttemptCount + 1);
        entity.NextAttemptAt = attemptedAt;
        entity.LeaseToken = null;
        entity.LeaseExpiresAt = null;
        entity.LastAttemptAt = attemptedAt;
        entity.LastGatewayPaymentStatus = gatewayPaymentStatus;
        entity.LastResultCode = resultCode;
        entity.LastError = conflict ? "Unresolved CSOB paid evidence conflict." : null;
        entity.UpdatedAt = Max(entity.UpdatedAt, attemptedAt);
        entity.CompletedAt = conflict || evidenceArrivedDuringClaim
            ? null
            : attemptedAt;
        entity.Version = checked(entity.Version + 1);

        await SaveAndClearAsync(cancellationToken);
        return conflict
            ? CsobPaymentRecoveryCompletion.RequiresAttention
            : evidenceArrivedDuringClaim
                ? CsobPaymentRecoveryCompletion.RescheduledForNewEvidence
            : CsobPaymentRecoveryCompletion.Completed;
    }

    public async Task<IReadOnlyList<PaymentReconciliationAdminItem>> ListOpenAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateLimit(limit);

        var openStates = new[]
        {
            (int)PaymentReconciliationState.Scheduled,
            (int)PaymentReconciliationState.Leased,
            (int)PaymentReconciliationState.RequiresAttention
        };

        return await (
            from recovery in _dbContext.CsobPaymentRecoveries.AsNoTracking()
            join initiation in _dbContext.PaymentInitiations.AsNoTracking()
                on recovery.PaymentId equals initiation.PaymentId
                into initiations
            from initiation in initiations.DefaultIfEmpty()
            // An unresolved evidence conflict needs operator review even if the
            // scheduler has already completed the row or another worker owns it.
            where openStates.Contains(recovery.State) || recovery.PaidEvidenceConflictReason.HasValue
            orderby
                (recovery.State == (int)PaymentReconciliationState.RequiresAttention ||
                    recovery.PaidEvidenceConflictReason.HasValue) descending,
                recovery.NextAttemptAt,
                recovery.PaymentId
            select new PaymentReconciliationAdminItem(
                recovery.PaymentId,
                PaymentProvider.Csob,
                recovery.ProviderReference,
                initiation == null ? null : initiation.CorrelationId,
                recovery.PaidEvidenceConflictReason.HasValue
                    ? PaymentReconciliationState.RequiresAttention
                    : (PaymentReconciliationState)recovery.State,
                recovery.AttemptCount,
                recovery.NextAttemptAt,
                recovery.LeaseExpiresAt,
                recovery.LastAttemptAt,
                recovery.LastBrowserReturnAt,
                recovery.LastGatewayPaymentStatus,
                recovery.LastResultCode,
                recovery.PaidEvidenceConflictReason.HasValue
                    ? "Unresolved CSOB paid evidence conflict."
                    : recovery.LastError,
                recovery.UpdatedAt))
            .Take(limit)
            .ToArrayAsync(cancellationToken);
    }

    private async Task<PaymentReconciliationState?> TransitionClaimAsync(
        CsobPaymentRecoveryClaim claim,
        PaymentReconciliationState targetState,
        DateTimeOffset attemptedAt,
        DateTimeOffset nextAttemptAt,
        int? gatewayPaymentStatus,
        int? resultCode,
        string? error,
        DateTimeOffset? completedAt,
        CancellationToken cancellationToken)
    {
        ValidateClaim(claim);
        ValidateTimestamp(attemptedAt, nameof(attemptedAt));

        var entity = await LockLiveClaimAsync(claim, attemptedAt, cancellationToken);

        if (entity is null)
        {
            return null;
        }

        if (entity.PaidEvidenceConflictReason.HasValue)
        {
            targetState = PaymentReconciliationState.RequiresAttention;
            error = "Unresolved CSOB paid evidence conflict.";
            nextAttemptAt = attemptedAt;
        }

        entity.State = (int)targetState;
        entity.AttemptCount = checked(entity.AttemptCount + 1);
        entity.NextAttemptAt = nextAttemptAt;
        entity.LeaseToken = null;
        entity.LeaseExpiresAt = null;
        entity.LastAttemptAt = attemptedAt;
        entity.LastGatewayPaymentStatus = gatewayPaymentStatus;
        entity.LastResultCode = resultCode;
        entity.LastError = NormalizeError(error);
        entity.UpdatedAt = Max(entity.UpdatedAt, attemptedAt);
        entity.CompletedAt = completedAt;
        entity.Version = checked(entity.Version + 1);

        await SaveAndClearAsync(cancellationToken);
        return targetState;
    }

    private async Task<CsobPaymentRecoveryEntity?> LockLiveClaimAsync(
        CsobPaymentRecoveryClaim claim,
        DateTimeOffset attemptedAt,
        CancellationToken cancellationToken)
    {
        var rows = await _dbContext.CsobPaymentRecoveries.FromSqlInterpolated(
            $"""
            SELECT * FROM payments.csob_payment_reconciliation
            WHERE payment_id = {claim.PaymentId} AND lease_token = {claim.LeaseToken}
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        var row = rows.SingleOrDefault();
        var decisionAt = claim.DecisionClock?.GetUtcNow() ?? attemptedAt;
        return row is not null && row.State == (int)PaymentReconciliationState.Leased &&
            row.ProviderReference == claim.ProviderReference && row.Version >= claim.Version &&
            row.LeaseExpiresAt > decisionAt
            ? row : null;
    }

    private async Task<int> ExecuteAuditedBatchAsync(
        Func<CancellationToken, Task<int>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(
                cancellationToken);

        try
        {
            var affected = await operation(cancellationToken);
            await SaveAndClearAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return affected;
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                _dbContext.ChangeTracker.Clear();
            }

            throw;
        }
    }

    private sealed record ScheduledRecovery(
        Guid PaymentId,
        string? ObservedProviderReference);

    private static CsobPaymentRecoveryEntity CreateRecovery(
        Guid paymentId,
        string? providerReference,
        PaymentReconciliationState state,
        DateTimeOffset createdAt,
        string? error)
    {
        return new CsobPaymentRecoveryEntity
        {
            PaymentId = paymentId,
            ProviderReference = providerReference,
            State = (int)state,
            AttemptCount = 0,
            NextAttemptAt = createdAt,
            LeaseToken = null,
            LeaseExpiresAt = null,
            LastAttemptAt = null,
            LastBrowserReturnAt = null,
            VerifiedExpiryReturnDttm = null,
            VerifiedExpiryResultCode = null,
            VerifiedExpiryPaymentStatus = null,
            VerifiedExpiryTextToSign = null,
            VerifiedExpirySignature = null,
            VerifiedExpiryObservedAt = null,
            LastGatewayPaymentStatus = null,
            LastResultCode = null,
            LastError = error,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            CompletedAt = null,
            Version = 1
        };
    }

    private void StageRecoveryAudit(
        Guid paymentId,
        string action,
        string description,
        DateTimeOffset occurredAt)
    {
        _auditTrail.Stage(AuditEntry.ForProcess(
            "payment-reconciliation",
            action,
            "payment",
            paymentId.ToString(),
            description,
            occurredAt));
    }

    private async Task SaveAndClearAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.ChangeTracker.Clear();
            throw;
        }
        catch
        {
            _dbContext.ChangeTracker.Clear();
            throw;
        }

        _dbContext.ChangeTracker.Clear();
    }

    private static string? NormalizeError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        var normalized = error.Trim();
        return normalized.Length <= MaximumErrorLength
            ? normalized
            : normalized[..MaximumErrorLength];
    }

    private static DateTimeOffset Max(
        DateTimeOffset first,
        DateTimeOffset second) =>
        first >= second ? first : second;

    private static void ValidateClaim(
        CsobPaymentRecoveryClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (claim.PaymentId == Guid.Empty || claim.LeaseToken == Guid.Empty)
        {
            throw new ArgumentException(
                "Reconciliation claim není platný.",
                nameof(claim));
        }
    }

    private static void ValidateTimestamp(
        DateTimeOffset value,
        string parameterName)
    {
        if (value == default)
        {
            throw new ArgumentException(
                "Čas nesmí být prázdný.",
                parameterName);
        }
    }

    private static void ValidateVerifiedExpiry(
        string? dttm,
        int? resultCode,
        int? paymentStatus,
        string? textToSign,
        string? signature,
        DateTimeOffset? observedAt)
    {
        var isAbsent =
            dttm is null &&
            resultCode is null &&
            paymentStatus is null &&
            textToSign is null &&
            signature is null &&
            observedAt is null;

        if (isAbsent)
        {
            return;
        }

        if (
            dttm is null ||
            dttm.Length != 14 ||
            !dttm.All(char.IsAsciiDigit) ||
            resultCode != 130 ||
            paymentStatus != 6 ||
            string.IsNullOrWhiteSpace(textToSign) ||
            textToSign.Length >
                CsobVerifiedReturnEvidence.MaximumTextToSignLength ||
            string.IsNullOrWhiteSpace(signature) ||
            signature.Length >
                CsobVerifiedReturnEvidence.MaximumSignatureLength ||
            signature.Any(char.IsWhiteSpace) ||
            observedAt is null ||
            observedAt == default)
        {
            throw new ArgumentException(
                "Ověřená expiry evidence ČSOB není konzistentní.",
                nameof(dttm));
        }
    }

    private static void ValidatePositiveDuration(
        TimeSpan value,
        string parameterName)
    {
        if (value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                "Limit musí být v rozsahu 1 až 100.");
        }
    }
}
