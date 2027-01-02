using System.Transactions;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class EfCsobPaidEvidenceStore(
    FuaPayDbContext dbContext,
    IApplicationTransaction transaction,
    IAuditTrail auditTrail) : ICsobPaidEvidenceStore
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    public async Task<CsobPaidEvidenceState?> FindAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(paymentId, Guid.Empty);
        var row = await dbContext.CsobPaymentRecoveries
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.PaymentId == paymentId, cancellationToken);

        return row is null ? null : Read(row);
    }

    public Task<CsobPaidEvidenceState> RecordAsync(
        Guid paymentId,
        CsobVerifiedPaidStatus observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(paymentId, Guid.Empty);
        ArgumentNullException.ThrowIfNull(observation);

        return CommitAsync(
            paymentId,
            observation.ProviderReference,
            async (row, ct) =>
            {

                // Read the canonical binding in a single statement without taking
                // initiation locks. The uncertain scheduler locks initiation before recovery.
                var binding = await (
                    from payment in dbContext.Payments.AsNoTracking()
                    join initiation in dbContext.PaymentInitiations.AsNoTracking()
                        on payment.Id equals initiation.PaymentId
                    where payment.Id == paymentId &&
                        payment.Provider == (int)PaymentProvider.Csob &&
                        payment.ProviderReference == observation.ProviderReference &&
                        initiation.Provider == (int)PaymentProvider.Csob &&
                        initiation.State == (int)PaymentInitiationState.Initialized
                    select new
                    {
                        initiation.OrderNumber,
                        initiation.CorrelationId,
                        payment.PurposeType,
                        payment.AmountMinorUnits,
                        payment.Status
                    })
                    .SingleOrDefaultAsync(ct)
                    ?? throw new InvalidOperationException("No canonical initialized CSOB payment binding for paid evidence.");

                var first = Read(row)?.FirstEvidence;
                CsobPaidEvidenceConflictReason? conflictReason = null;

                if (first is null)
                {
                    if (observation.VerifiedAt < row.CreatedAt)
                    {
                        throw new InvalidOperationException("Paid evidence predates the recovery row.");
                    }

                    row.PaidEvidenceVersion = CsobVerifiedPaidStatus.CurrentVersion;
                    row.PaidEvidenceProviderReference = observation.ProviderReference;
                    row.PaidEvidenceOrderNumber = binding.OrderNumber;
                    row.PaidEvidenceInitiationCorrelationId = binding.CorrelationId;
                    row.PaidEvidencePurpose = binding.PurposeType;
                    row.PaidEvidenceAmountMinorUnits = binding.AmountMinorUnits;
                    row.PaidEvidenceResultCode = observation.ResultCode;
                    row.PaidEvidencePaymentStatus = (int)observation.Status;
                    row.PaidEvidenceResponseDttm = observation.ResponseDttm;
                    row.PaidEvidenceRequestStartedAt = observation.RequestStartedAt;
                    row.PaidEvidenceResponseReceivedAt = observation.ResponseReceivedAt;
                    row.PaidEvidenceVerifiedAt = observation.VerifiedAt;
                    row.PaidEvidenceGatewayIdentity = observation.GatewayIdentity;
                    row.PaidEvidenceGatewayKeyFingerprint = observation.GatewayKeyFingerprint;
                    StageAudit(row, "payment.csob-paid-evidence-recorded", $"Verified CSOB payment/status 0/{(int)observation.Status}.", observation.VerifiedAt);
                }
                else if (first.OrderNumber != binding.OrderNumber ||
                    first.InitiationCorrelationId != binding.CorrelationId ||
                    (int)first.Purpose != binding.PurposeType ||
                    first.ExpectedAmount.MinorUnits != binding.AmountMinorUnits)
                {
                    conflictReason = CsobPaidEvidenceConflictReason.LocalBindingChanged;
                }
                else if (first.Observation.GatewayIdentity != observation.GatewayIdentity ||
                    first.Observation.GatewayKeyFingerprint != observation.GatewayKeyFingerprint)
                {
                    conflictReason = CsobPaidEvidenceConflictReason.GatewayAuthorityChanged;
                }

                if (binding.Status is not ((int)PaymentStatus.Pending or (int)PaymentStatus.Succeeded))
                {
                    conflictReason ??= CsobPaidEvidenceConflictReason.IncompatibleLocalState;
                }

                var conflictRecorded = conflictReason.HasValue && RecordFirstConflict(
                    row, new CsobPaidEvidenceConflict(conflictReason.Value, observation.VerifiedAt));

                if (first is null || conflictRecorded)
                {
                    await SaveAsync(row, ct);
                }

                return Read(row)!;
            },
            cancellationToken);
    }

    public Task<CsobPaidEvidenceState> RecordConflictAsync(
        Guid paymentId,
        string providerReference,
        CsobPaidEvidenceConflict conflict,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(paymentId, Guid.Empty);
        CsobPayId.RequireCanonical(providerReference);
        ArgumentNullException.ThrowIfNull(conflict);

        return CommitAsync(
            paymentId,
            providerReference,
            async (row, ct) =>
            {
                if (RecordFirstConflict(row, conflict))
                {
                    await SaveAsync(row, ct);
                }

                return Read(row)!;
            },
            cancellationToken);
    }

    private async Task<CsobPaidEvidenceState> CommitAsync(
        Guid paymentId,
        string providerReference,
        Func<CsobPaymentRecoveryEntity, CancellationToken, Task<CsobPaidEvidenceState>> operation,
        CancellationToken cancellationToken)
    {
        if (Transaction.Current is not null || dbContext.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Paid evidence requires its own clean transaction scope.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WriteTimeout);
        return await transaction.ExecuteWithCommitReadbackAsync(
            async ct =>
            {
                var row = await LockRecoveryAsync(paymentId, providerReference, ct);
                dbContext.Attach(row);

                try
                {
                    return await operation(row, ct);
                }
                finally
                {
                    dbContext.Entry(row).State = EntityState.Detached;
                }
            },
            timeout.Token);
    }


    internal async Task RecordConflictUnderLockAsync(
        CsobPaymentRecoveryEntity row,
        CsobPaidEvidenceConflict conflict,
        CancellationToken cancellationToken)
    {
        if (dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("A locked conflict write requires a transaction.");
        }

        dbContext.Attach(row);
        try
        {
            if (RecordFirstConflict(row, conflict))
            {
                await SaveAsync(row, cancellationToken);
            }
        }
        finally
        {
            dbContext.Entry(row).State = EntityState.Detached;
        }
    }

    internal async Task<CsobPaymentRecoveryEntity> LockRecoveryAsync(
        Guid paymentId,
        string providerReference,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.CsobPaymentRecoveries
            .FromSqlInterpolated(
                $"""
                SELECT * FROM payments.csob_payment_reconciliation
                WHERE payment_id = {paymentId}
                FOR UPDATE
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var row = rows.SingleOrDefault();
        if (row is null || !string.Equals(row.ProviderReference, providerReference, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("No matching CSOB recovery row for paid evidence.");
        }

        return row;
    }

    private bool RecordFirstConflict(CsobPaymentRecoveryEntity row, CsobPaidEvidenceConflict conflict)
    {
        if (!row.PaidEvidenceVerifiedAt.HasValue)
        {
            throw new InvalidOperationException("A paid evidence conflict requires existing paid evidence.");
        }

        if (row.PaidEvidenceConflictReason.HasValue)
        {
            return false;
        }

        row.PaidEvidenceConflictReason = (int)conflict.Reason;
        row.PaidEvidenceConflictObservedAt = conflict.ObservedAt;
        row.PaidEvidenceConflictResultCode = conflict.ResultCode;
        row.PaidEvidenceConflictPaymentStatus = conflict.PaymentStatus;
        StageAudit(row, "payment.csob-paid-evidence-conflict", $"Unresolved paid evidence conflict: {conflict.Reason}.", conflict.ObservedAt);
        return true;
    }

    private async Task SaveAsync(CsobPaymentRecoveryEntity row, CancellationToken cancellationToken)
    {
        row.Version = checked(row.Version + 1);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private void StageAudit(CsobPaymentRecoveryEntity row, string action, string description, DateTimeOffset observedAt) =>
        auditTrail.Stage(AuditEntry.ForProcess(
            "payment-reconciliation", action, "payment", row.PaymentId.ToString(), description, observedAt));

    internal static CsobPaidEvidenceState? Read(CsobPaymentRecoveryEntity row)
    {
        if (!row.PaidEvidenceVersion.HasValue)
        {
            return null;
        }

        if (row.PaidEvidenceVersion != CsobVerifiedPaidStatus.CurrentVersion || row.PaidEvidenceResultCode != 0)
        {
            throw new InvalidDataException("Unsupported paid evidence format.");
        }

        var observation = new CsobVerifiedPaidStatus(
            row.PaidEvidenceProviderReference!,
            (CsobPaidStatus)row.PaidEvidencePaymentStatus!.Value,
            row.PaidEvidenceResponseDttm!,
            row.PaidEvidenceRequestStartedAt!.Value,
            row.PaidEvidenceResponseReceivedAt!.Value,
            row.PaidEvidenceVerifiedAt!.Value,
            row.PaidEvidenceGatewayIdentity!,
            row.PaidEvidenceGatewayKeyFingerprint!);
        var evidence = new CsobPaidEvidence(
            row.PaymentId,
            row.PaidEvidenceOrderNumber!.Value,
            row.PaidEvidenceInitiationCorrelationId!.Value,
            (PaymentPurposeType)row.PaidEvidencePurpose!.Value,
            new Money(row.PaidEvidenceAmountMinorUnits!.Value),
            observation);
        var conflict = row.PaidEvidenceConflictReason is { } reason
            ? new CsobPaidEvidenceConflict(
                (CsobPaidEvidenceConflictReason)reason,
                row.PaidEvidenceConflictObservedAt!.Value,
                row.PaidEvidenceConflictResultCode,
                row.PaidEvidenceConflictPaymentStatus)
            : null;
        return new CsobPaidEvidenceState(evidence, conflict);
    }
}
