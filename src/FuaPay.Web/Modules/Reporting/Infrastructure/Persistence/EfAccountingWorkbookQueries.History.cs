using FuaPay.Web.Modules.Credits.Domain;
using FuaPay.Web.Modules.FinancialDocuments.Domain;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Reporting.Application;

namespace FuaPay.Web.Modules.Reporting.Infrastructure.Persistence;

internal sealed partial class EfAccountingWorkbookQueries
{
    private async Task<AccountingHistoricalEvidence> ReadHistoricalEvidence(
        DateTimeOffset from, DateTimeOffset cutoff, CancellationToken token)
    {
        // Select evidence by canonical effect, separately from the capped monthly reporting graph.
        // Keep the entire walk in the same repeatable-read snapshot and the same query budget.
        var history = db.CreditMovements.Where(row => row.RecordedAt < from);
        var credits = history.Where(row => row.MovementType == (int)CreditMovementType.Credit)
            .Select(row => row.OperationId);
        var debits = history.Where(row => row.MovementType == (int)CreditMovementType.Debit)
            .Select(row => row.OperationId);
        var wallets = db.Payments.Where(row => credits.Contains(row.Id) &&
            row.Provider == (int)PaymentProvider.Csob && row.PurposeType == (int)PaymentPurposeType.CreditTopUp);
        var historicalWalletIds = wallets.Select(row => row.Id);
        var refunds = db.SettlementReturns.Where(row => row.State == (int)SettlementReturnState.Completed &&
            (row.CompletedAt == null || row.CompletedAt < cutoff) &&
            ((row.Kind == (int)SettlementReturnKind.CardTopUp &&
                ((row.OriginalPaymentId.HasValue && historicalWalletIds.Contains(row.OriginalPaymentId.Value)) ||
                    debits.Contains(row.Id))) ||
                (row.Kind == (int)SettlementReturnKind.CreditJob && credits.Contains(row.Id))));
        var refundIds = refunds.Select(row => row.Id);
        var payments = await ReadAsync(wallets, token, HistoryLimit);
        var initiations = await ReadAsync(db.PaymentInitiations.Where(row => historicalWalletIds.Contains(row.PaymentId))
            .Select(row => new AccountingInitiation(row.PaymentId, row.Provider, row.State, row.OrderNumber)), token, HistoryLimit);
        var recoveries = await ReadAsync(db.CsobPaymentRecoveries.Where(row => historicalWalletIds.Contains(row.PaymentId))
            .Select(row => new AccountingRecovery(row.PaymentId, row.PaidEvidenceConflictReason.HasValue
                ? (int)PaymentReconciliationState.RequiresAttention : row.State)), token, HistoryLimit);
        var returns = await ReadAsync(refunds, token, HistoryLimit);
        var attempts = await ReadAsync(db.SettlementReturnProviderAttempts.Where(row =>
            row.State == (int)SettlementReturnProviderAttemptState.Confirmed && refundIds.Contains(row.SettlementReturnId)),
            token, HistoryLimit);
        var jobs = await ReadAsync(db.Jobs.Where(row => debits.Contains(row.Id)), token, HistoryLimit);
        var documents = await ReadAsync(db.FinancialDocuments.Where(row =>
            row.SourceType == (int)FinancialDocumentSourceType.Payment && historicalWalletIds.Contains(row.SourceId)),
            token, HistoryLimit);
        var safeQ = await ReadAsync(db.LegacySafeQCreditTransfers.Where(row => credits.Contains(row.CommandId)),
            token, HistoryLimit);
        var manual = await ReadAsync(db.ManualCreditTopUpCommands.Where(row => credits.Contains(row.CommandId)),
            token, HistoryLimit);
        var operations = history.Select(row => row.OperationId);
        var adjustments = await ReadAsync(db.CreditAdjustmentCommands.Where(row => operations.Contains(row.CommandId)),
            token, HistoryLimit);
        var prints = await ReadAsync(db.PrintReservations.Where(row => row.Status == (int)PrintReservationStatus.Captured &&
            row.DebitOperationId.HasValue && debits.Contains(row.DebitOperationId.Value)), token, HistoryLimit);

        return new(payments, initiations, recoveries, returns, attempts, jobs, documents, manual, safeQ, adjustments, prints);
    }
}
