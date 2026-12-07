using FuaPay.Web.Modules.Access.Infrastructure.Persistence;
using FuaPay.Web.Modules.Credits.Infrastructure.Persistence;
using FuaPay.Web.Modules.FinancialDocuments.Infrastructure.Persistence;
using FuaPay.Web.Modules.Jobs.Infrastructure.Persistence;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;
using FuaPay.Web.Modules.ServiceUnits.Infrastructure.Persistence;

namespace FuaPay.Web.Modules.Reporting.Application;

internal sealed record AccountingSnapshot(
    AccountingPeriod Period, DateTimeOffset CapturedAt, DateTimeOffset Cutoff,
    AccountingRawTotals RawTotals,
    CreditAccountEntity[] Accounts, CreditMovementEntity[] Movements, PaymentEntity[] Payments,
    AccountingInitiation[] Initiations, AccountingRecovery[] Recoveries, SettlementReturnEntity[] Returns,
    SettlementReturnProviderAttemptEntity[] Attempts, JobEntity[] Jobs, ServiceUnitEntity[] Units,
    FinancialDocumentEntity[] Documents, ManualCreditTopUpCommandEntity[] ManualTopUps,
    LegacySafeQCreditTransferEntity[] SafeQTransfers, CreditAdjustmentCommandEntity[] Adjustments,
    PrintReservationEntity[] Prints, AccessUserEntity[] Users)
{
    public bool Includes(DateTimeOffset? time) => time >= Period.From && time < Cutoff;
    public AccountingHistoricalEvidence? HistoricalEvidence { get; init; }
    public bool HistoricalEvidenceLimitReached { get; init; }

    public AccountingSnapshot WithHistoricalEvidence(AccountingHistoricalEvidence history) => this with
    {
        Payments = Merge(Payments, history.Payments, item => item.Id),
        Initiations = Merge(Initiations, history.Initiations, item => item.PaymentId),
        Recoveries = Merge(Recoveries, history.Recoveries, item => item.PaymentId),
        Returns = Merge(Returns, history.Returns, item => item.Id),
        Attempts = Merge(Attempts, history.Attempts, item => item.Id),
        Jobs = Merge(Jobs, history.Jobs, item => item.Id),
        Documents = Merge(Documents, history.Documents, item => (item.SourceType, item.SourceId)),
        ManualTopUps = Merge(ManualTopUps, history.ManualTopUps, item => item.CommandId),
        SafeQTransfers = Merge(SafeQTransfers, history.SafeQTransfers, item => item.CommandId),
        Adjustments = Merge(Adjustments, history.Adjustments, item => item.CommandId),
        Prints = Merge(Prints, history.Prints, item => item.Id)
    };

    private static T[] Merge<T, TKey>(T[] period, T[] history, Func<T, TKey> identity) =>
        period.Concat(history).DistinctBy(identity).ToArray();
}

internal sealed record AccountingHistoricalEvidence(
    PaymentEntity[] Payments, AccountingInitiation[] Initiations, AccountingRecovery[] Recoveries,
    SettlementReturnEntity[] Returns, SettlementReturnProviderAttemptEntity[] Attempts, JobEntity[] Jobs,
    FinancialDocumentEntity[] Documents, ManualCreditTopUpCommandEntity[] ManualTopUps,
    LegacySafeQCreditTransferEntity[] SafeQTransfers, CreditAdjustmentCommandEntity[] Adjustments,
    PrintReservationEntity[] Prints);

internal sealed record AccountingRawTotals(int Payments, long Receipts, int Returns, long ReturnAmounts);

internal sealed record AccountingInitiation(Guid PaymentId, int Provider, int State, long OrderNumber);
internal sealed record AccountingRecovery(Guid PaymentId, int State);

internal sealed class AccountingWorkbookLimitException : Exception;
internal sealed class AccountingWorkbookFuturePeriodException : Exception;
