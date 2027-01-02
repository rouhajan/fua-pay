using System.Transactions;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Auditing;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class EfCsobRefundEvidenceStore(
    FuaPayDbContext dbContext,
    IApplicationTransaction transaction,
    IAuditTrail auditTrail) : ICsobRefundEvidenceStore
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    internal const string RecordedAction = "settlement-return.csob-refund-evidence-recorded";

    public async Task<CsobRefundEvidence?> FindAsync(
        Guid attemptId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(attemptId, Guid.Empty);
        var row = await dbContext.SettlementReturnProviderAttempts.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == attemptId, cancellationToken);
        return row is null ? null : Read(row);
    }

    public async Task<CsobRefundEvidence> RecordAsync(
        Guid attemptId,
        Guid settlementReturnId,
        Guid requestId,
        CsobVerifiedRefundObservation observation,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(attemptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(settlementReturnId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(requestId, Guid.Empty);
        ArgumentNullException.ThrowIfNull(observation);
        if (Transaction.Current is not null || dbContext.Database.CurrentTransaction is not null ||
            dbContext.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Refund evidence requires its own clean transaction scope.");
        }

        // Keep the timeout alive for the entire asynchronous commit.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WriteTimeout);
        return await transaction.ExecuteWithCommitReadbackAsync(
            async ct =>
            {
                var rows = await dbContext.SettlementReturnProviderAttempts
                    .FromSqlInterpolated(
                        $"""
                        SELECT * FROM payments.settlement_return_provider_attempts
                        WHERE id = {attemptId}
                        FOR UPDATE
                        """)
                    .AsNoTracking()
                    .ToListAsync(ct);
                var row = rows.SingleOrDefault() ??
                    throw new InvalidOperationException("Refund attempt does not exist.");
                if (row.SettlementReturnId != settlementReturnId ||
                    row.Provider != (int)PaymentProvider.Csob ||
                    row.Operation != (int)SettlementReturnProviderOperation.Refund ||
                    !string.Equals(row.ProviderReference, observation.Result.PayId, StringComparison.Ordinal) ||
                    row.StartedAt is null || row.StartedAt > observation.RequestStartedAt)
                {
                    throw new InvalidOperationException("Direct refund observation does not match the started attempt.");
                }

                // Immutable source identity, read without acquiring job/account locks.
                // This store never changes settlement, holds, credit, or provider attempt state.
                var binding = await (
                    from item in dbContext.SettlementReturns.AsNoTracking()
                    join payment in dbContext.Payments.AsNoTracking()
                        on item.OriginalPaymentId equals (Guid?)payment.Id
                    where item.Id == settlementReturnId &&
                        item.RequestId == requestId &&
                        payment.Provider == (int)PaymentProvider.Csob &&
                        payment.Status == (int)PaymentStatus.Succeeded &&
                        payment.ProviderReference == row.ProviderReference &&
                        payment.CustomerUserId == item.CustomerUserId &&
                        ((item.Kind == (int)SettlementReturnKind.CardTopUp &&
                          payment.PurposeType == (int)PaymentPurposeType.CreditTopUp &&
                          payment.JobId == null && item.JobId == null) ||
                         (item.Kind == (int)SettlementReturnKind.CardJob &&
                          payment.PurposeType == (int)PaymentPurposeType.Job &&
                          payment.JobId == item.JobId && item.JobId != null))
                    select new { Return = item, PaymentAmount = payment.AmountMinorUnits })
                    .SingleOrDefaultAsync(ct) ??
                    throw new InvalidOperationException("No matching original refund source.");

                var partial = observation.RequestedAmountMinorUnits.HasValue;
                if (partial
                    ? binding.Return.Kind != (int)SettlementReturnKind.CardJob ||
                      observation.RequestedAmountMinorUnits != binding.Return.AmountMinorUnits ||
                      binding.Return.AmountMinorUnits >= binding.PaymentAmount
                    : binding.Return.AmountMinorUnits != binding.PaymentAmount)
                {
                    throw new InvalidOperationException("Direct refund observation has a different request amount or mode.");
                }

                var evidence = new CsobRefundEvidence(
                    row.Id, row.SettlementReturnId, binding.Return.RequestId,
                    binding.Return.OriginalPaymentId!.Value, binding.Return.AdministratorUserId,
                    binding.Return.AmountMinorUnits, partial, observation.Result.PayId,
                    observation.Result.ResultCode, observation.Result.PaymentStatus,
                    observation.RequestDttm, observation.ResponseDttm,
                    NormalizeTime(observation.RequestStartedAt),
                    NormalizeTime(observation.ResponseReceivedAt),
                    NormalizeTime(observation.VerifiedAt),
                    observation.GatewayIdentity, observation.GatewayKeyFingerprint);
                evidence.Validate();

                var existing = Read(row);
                if (existing is not null)
                {
                    if (existing != evidence)
                    {
                        throw new InvalidOperationException("The first direct refund evidence cannot be replaced.");
                    }

                    return existing;
                }

                if (row.State is not ((int)SettlementReturnProviderAttemptState.InProgress or
                    (int)SettlementReturnProviderAttemptState.Uncertain) ||
                    binding.Return.State is not ((int)SettlementReturnState.InProgress or
                    (int)SettlementReturnState.RequiresAttention))
                {
                    throw new InvalidOperationException("A first refund observation requires an active attempt and return.");
                }

                dbContext.Attach(row);
                try
                {
                    row.RefundEvidenceVersion = CsobRefundEvidence.CurrentVersion;
                    row.RefundEvidenceRequestId = evidence.RequestId;
                    row.RefundEvidenceOriginalPaymentId = evidence.OriginalPaymentId;
                    row.RefundEvidenceAdministratorUserId = evidence.AdministratorUserId;
                    row.RefundEvidenceAmountMinorUnits = evidence.AmountMinorUnits;
                    row.RefundEvidenceIsPartial = evidence.IsPartial;
                    row.RefundEvidenceProviderReference = evidence.ProviderReference;
                    row.RefundEvidenceResultCode = evidence.ResultCode;
                    row.RefundEvidencePaymentStatus = evidence.PaymentStatus;
                    row.RefundEvidenceRequestDttm = evidence.RequestDttm;
                    row.RefundEvidenceResponseDttm = evidence.ResponseDttm;
                    row.RefundEvidenceRequestStartedAt = evidence.RequestStartedAt;
                    row.RefundEvidenceResponseReceivedAt = evidence.ResponseReceivedAt;
                    row.RefundEvidenceVerifiedAt = evidence.VerifiedAt;
                    row.RefundEvidenceGatewayIdentity = evidence.GatewayIdentity;
                    row.RefundEvidenceGatewayKeyFingerprint = evidence.GatewayKeyFingerprint;
                    row.Version = checked(row.Version + 1);
                    auditTrail.Stage(AuditEntry.ForUser(
                        evidence.AdministratorUserId, RecordedAction, "settlement-return",
                        evidence.SettlementReturnId.ToString(),
                        $"Direct verified refund observation recorded: result 0/{evidence.PaymentStatus}; " +
                        "local attestation, not authority to repeat or complete a refund.",
                        evidence.VerifiedAt));
                    await dbContext.SaveChangesAsync(ct);
                    return evidence;
                }
                finally
                {
                    dbContext.Entry(row).State = EntityState.Detached;
                }
            },
            timeout.Token);
    }

    private static CsobRefundEvidence? Read(SettlementReturnProviderAttemptEntity row)
    {
        if (!row.RefundEvidenceVersion.HasValue)
        {
            return null;
        }

        if (row.RefundEvidenceVersion != CsobRefundEvidence.CurrentVersion ||
            row.RefundEvidenceProviderReference != row.ProviderReference)
        {
            throw new InvalidDataException("Invalid persisted refund evidence identity or version.");
        }

        var evidence = new CsobRefundEvidence(
            row.Id, row.SettlementReturnId, row.RefundEvidenceRequestId!.Value,
            row.RefundEvidenceOriginalPaymentId!.Value, row.RefundEvidenceAdministratorUserId!.Value,
            row.RefundEvidenceAmountMinorUnits!.Value, row.RefundEvidenceIsPartial!.Value,
            row.RefundEvidenceProviderReference!, row.RefundEvidenceResultCode!.Value,
            row.RefundEvidencePaymentStatus!.Value, row.RefundEvidenceRequestDttm!,
            row.RefundEvidenceResponseDttm!, row.RefundEvidenceRequestStartedAt!.Value,
            row.RefundEvidenceResponseReceivedAt!.Value, row.RefundEvidenceVerifiedAt!.Value,
            row.RefundEvidenceGatewayIdentity!, row.RefundEvidenceGatewayKeyFingerprint!);
        evidence.Validate();
        return evidence;
    }

    private static DateTimeOffset NormalizeTime(DateTimeOffset value)
    {
        // PostgreSQL timestamps have microsecond precision.
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % 10, TimeSpan.Zero);
    }
}
