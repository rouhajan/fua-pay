using System.Globalization;

using FuaPay.Web.BuildingBlocks.Application;
using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.BuildingBlocks.Persistence;
using FuaPay.Web.Modules.Credits.Domain;
using FuaPay.Web.Modules.FinancialDocuments.Domain;
using FuaPay.Web.Modules.Jobs.Domain;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class EfCsobPaymentCommitReader(IServiceScopeFactory scopes) : ICsobPaymentCommitReader
{
    public Task<CsobPaidEvidenceState?> ReadEvidenceAsync(
        CsobPaymentRecoveryClaim claim,
        CancellationToken cancellationToken) =>
        ReadUnderRecoveryLockAsync(
            claim,
            (_, row, _) => Task.FromResult(EfCsobPaidEvidenceStore.Read(row)),
            cancellationToken);

    public Task<CsobSettlementCommitState> ReadSettlementAsync(
        CsobPaymentRecoveryClaim claim,
        CancellationToken cancellationToken) =>
        ReadUnderRecoveryLockAsync(
            claim,
            ReadSettlementInsideAsync,
            cancellationToken);

    private async Task<T> ReadUnderRecoveryLockAsync<T>(
        CsobPaymentRecoveryClaim claim,
        Func<FuaPayDbContext, CsobPaymentRecoveryEntity, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<FuaPayDbContext>();
        var evidence = services.GetRequiredService<EfCsobPaidEvidenceStore>();

        return await services.GetRequiredService<IApplicationTransaction>().ExecuteTopLevelAsync(
            async ct =>
            {
                var row = await evidence.LockRecoveryAsync(claim.PaymentId, claim.ProviderReference, ct);
                return await read(db, row, ct);
            },
            budget.Token);
    }

    private static async Task<CsobSettlementCommitState> ReadSettlementInsideAsync(
        FuaPayDbContext db,
        CsobPaymentRecoveryEntity recovery,
        CancellationToken cancellationToken)
    {
        var first = EfCsobPaidEvidenceStore.Read(recovery)?.FirstEvidence;
        var payment = await db.Payments.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == recovery.PaymentId, cancellationToken);
        var initiation = await db.PaymentInitiations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PaymentId == recovery.PaymentId, cancellationToken);
        if (first is null || payment is null || initiation is null ||
            payment.Provider != (int)PaymentProvider.Csob ||
            payment.ProviderReference != first.Observation.ProviderReference ||
            payment.PurposeType != (int)first.Purpose ||
            payment.AmountMinorUnits != first.ExpectedAmount.MinorUnits ||
            initiation.Provider != (int)PaymentProvider.Csob ||
            initiation.State != (int)PaymentInitiationState.Initialized ||
            initiation.CorrelationId != first.InitiationCorrelationId ||
            initiation.OrderNumber != first.OrderNumber)
        {
            return CsobSettlementCommitState.Indeterminate;
        }

        var movements = await db.CreditMovements.AsNoTracking()
            .Where(row => row.OperationId == payment.Id)
            .Select(row => new { row.Account.OwnerId, row.MovementType, row.AmountMinorUnits })
            .ToListAsync(cancellationToken);
        var job = payment.JobId is { } jobId
            ? await db.Jobs.AsNoTracking().SingleOrDefaultAsync(row => row.Id == jobId, cancellationToken)
            : null;
        var documents = await db.FinancialDocuments.AsNoTracking()
            .Where(row => row.SourceType == (int)FinancialDocumentSourceType.Payment && row.SourceId == payment.Id)
            .ToListAsync(cancellationToken);
        var audits = await db.AuditEvents.AsNoTracking()
            .Where(row => row.EntityType == "payment" && row.EntityId == payment.Id.ToString() && row.Action == "payment.succeeded")
            .ToListAsync(cancellationToken);
        var notification = await db.NotificationOutbox.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == payment.Id, cancellationToken);

        if (payment.Status == (int)PaymentStatus.Pending)
        {
            return movements.Count == 0 && documents.Count == 0 && audits.Count == 0 && notification is null &&
                (payment.JobId is null || job is { PaymentStatus: (int)JobPaymentStatus.Unpaid, SettlementReferenceId: null })
                ? CsobSettlementCommitState.RolledBack
                : CsobSettlementCommitState.Indeterminate;
        }

        if (payment.Status != (int)PaymentStatus.Succeeded || !payment.CompletedAt.HasValue ||
            documents.Count != 1 || audits.Count != 1 ||
            audits[0].ActorProcessName != "payment-provider" || audits[0].OccurredAt != payment.CompletedAt ||
            notification is null || notification.Type != "payment.succeeded" ||
            notification.RecipientUserId != payment.CustomerUserId || notification.CreatedAt != payment.CompletedAt)
        {
            return CsobSettlementCommitState.Indeterminate;
        }

        var document = documents[0];
        if (document.Provider != "Csob" || document.ProviderReference != payment.ProviderReference ||
            document.ProviderOrderNumber != initiation.OrderNumber.ToString(CultureInfo.InvariantCulture) ||
            document.CustomerUserId != payment.CustomerUserId || document.Currency != Money.CurrencyCode ||
            document.AmountMinorUnits != payment.AmountMinorUnits || document.JobId != payment.JobId ||
            document.SettlementMethod != (int)FinancialDocumentSettlementMethod.PaymentProvider)
        {
            return CsobSettlementCommitState.Indeterminate;
        }

        var canonical = first.Purpose switch
        {
            PaymentPurposeType.CreditTopUp =>
                document.DocumentType == (int)FinancialDocumentType.CardWalletTopUp && movements.Count == 1 &&
                movements[0].OwnerId == payment.CustomerUserId &&
                movements[0].MovementType == (int)CreditMovementType.Credit &&
                movements[0].AmountMinorUnits == payment.AmountMinorUnits,
            PaymentPurposeType.Job =>
                document.DocumentType == (int)FinancialDocumentType.DirectJobCardPayment &&
                movements.Count == 0 &&
                job is { PaymentStatus: (int)JobPaymentStatus.Paid, SettlementType: (int)JobSettlementType.DirectPayment } &&
                job.SettlementReferenceId == payment.Id && job.CustomerUserId == payment.CustomerUserId &&
                job.PriceMinorUnits == payment.AmountMinorUnits && job.SettledAt == document.FinancialEventAt,
            _ => false
        };
        return canonical ? CsobSettlementCommitState.Committed : CsobSettlementCommitState.Indeterminate;
    }
}
