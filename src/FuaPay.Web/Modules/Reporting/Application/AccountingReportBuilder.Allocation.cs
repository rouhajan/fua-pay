using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.Modules.Credits.Application;
using FuaPay.Web.Modules.Credits.Infrastructure.Persistence;
using FuaPay.Web.Modules.Payments.Application;
using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

namespace FuaPay.Web.Modules.Reporting.Application;

internal sealed partial class AccountingReportBuilder
{
    private AccountingSnapshot Snapshot => data;

    private AccountingAllocation ReadAllocation(
        Dictionary<Guid, AccountingCardRow> payments, Dictionary<Guid, AccountingCardRow> returns,
        bool ledgerComplete, int openReturns)
    {
        var issues = new List<AccountingProblem>();
        var accounts = new Dictionary<Guid, AccountingFundingAccount>();
        var movements = new Dictionary<Guid, AccountingFundingMovement>();
        var events = new Dictionary<Guid, AccountingAllocationEvent>();
        if (!ledgerComplete || data.HistoricalEvidenceLimitReached)
        {
            issues.Add(new("ALLOCATION_HISTORY", "Pro rozúčtování chybí souvislá nebo dostupná historie.",
                "CreditMovement"));
        }
        else
        {
            var evidence = this;
            if (data.HistoricalEvidence is { } history)
            {
                // Replay evidence must not change period-scoped payment, document or C1 diagnostics.
                evidence = new AccountingReportBuilder(data.WithHistoricalEvidence(history), classroomSource);
                payments = evidence.ReadPayments();
                returns = evidence.ReadReturns(payments);
            }

            var origins = new FundingOrigins(evidence, payments, returns);
            foreach (var group in data.Movements.Where(item => item.RecordedAt < data.Cutoff)
                .GroupBy(item => item.AccountId).OrderBy(group => group.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var account = _accounts[group.Key];
                try
                {
                    if (TryReplay(account, group, origins, movements, out var funding, out var issue))
                    {
                        accounts.Add(account.Id, funding);
                    }
                    else
                    {
                        issues.Add(issue);
                    }
                }
                catch (OverflowException)
                {
                    issues.Add(new("ALLOCATION_HISTORY", "Přetečení při rekonstrukci kreditního účtu.", "CreditAccount", account.Id));
                }
            }
        }

        foreach (var transfer in data.SafeQTransfers.Where(row => data.Includes(row.AcceptedAt)))
        {
            if (!_movements.TryGetValue(transfer.CommandId, out var movement) ||
                !_accounts.TryGetValue(movement.AccountId, out var account) || !TrySigned(movement, out var signed) ||
                !FundingOrigins.IsVerifiedSafeQ(transfer, account, movement, signed) || movement.RecordedAt >= data.Cutoff)
            {
                issues.Add(new("ALLOCATION_ORIGIN", "Převod SafeQ nemá ověřený účetní účinek k řezu.",
                    "LegacySafeQCreditTransfer", transfer.CommandId, transfer.AmountMinorUnits));
            }
        }

        var units = data.Units.ToLookup(item => item.Id);
        foreach (var item in _centres)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var printed = item.Print > 0;
            var classroom = printed && item.SourceId == classroomSource;
            var unit = printed ? classroom ? classroomUnit : null : _jobs[item.SourceId].ServiceUnitId;
            if (unit is not { } id || units[id].Count() != 1 || string.IsNullOrWhiteSpace(units[id].Single().Code))
            {
                issues.Add(new("ALLOCATION_CENTRE", "Událost postrádá jednoznačné účetní středisko.",
                    printed ? "PrintSource" : "Job", item.SourceId));
                unit = null;
            }

            movements.TryGetValue(item.Id, out var split);
            var creditReturn = item.Returned > 0 && !returns.ContainsKey(item.Id);
            var needsSplit = item.Credit > 0 || printed || creditReturn;
            var gross = checked(item.Card + item.Credit + item.Print);
            long? entitlement = needsSplit ? split is null ? null : checked(split.Consumed.Other - split.Restored.Other)
                : checked(gross - item.Returned);
            var original = split?.OriginalOperationId ??
                (returns.TryGetValue(item.Id, out var cardReturn) ? cardReturn.PaymentId : null);
            if (item.Card > 0)
            {
                original = _jobs[item.SourceId].SettlementReferenceId;
            }
            if (needsSplit && split is null)
            {
                issues.Add(new("ALLOCATION_SPLIT", "Chybí doložené členění financování služby.", "ServiceEvent", item.Id));
            }

            if (!events.TryAdd(item.Id, new(item.Id, unit, classroom, gross, item.Returned,
                needsSplit ? split?.Consumed.Historical : 0, needsSplit ? split?.Restored.Historical : 0, entitlement, original)))
            {
                issues.Add(new("ALLOCATION_EVENT", "Identita účetní události není jedinečná.", "ServiceEvent", item.Id));
            }
        }

        if (openReturns != 0 || _problems.Any(item => item.Code is "RECONCILIATION" or "PAYMENT" or "PAYMENT_TIME" or
            "RETURN" or "JOB_SETTLEMENT" or "CENTRE_RETURN" or "PRINT_DEBIT" or "MOVEMENT" or "MOVEMENT_ORIGIN" or
            "MANUAL_CREDIT" or "DOCUMENT_MISSING" or "DOCUMENT_CONFLICT" or "DOCUMENT_SNAPSHOT"))
        {
            issues.Add(new("ALLOCATION_EVIDENCE", "Rozúčtování má chybějící nebo neuzavřené finanční podklady.", "Kontroly"));
        }
        if (_boundaryEffects != 0)
        {
            issues.Add(new("ALLOCATION_PERIOD", "Karetní událost a účetní účinek spadají do různých období.", "Payment"));
        }

        return new(accounts, movements, events, issues.Distinct().OrderBy(item => item.Code, StringComparer.Ordinal)
            .ThenBy(item => item.Id).ToArray());
    }

    private bool TryReplay(CreditAccountEntity account, IEnumerable<CreditMovementEntity> history, FundingOrigins origins,
        Dictionary<Guid, AccountingFundingMovement> output, out AccountingFundingAccount funding, out AccountingProblem issue)
    {
        funding = new(default, default, default, default, default, default);
        issue = new("ALLOCATION_HISTORY", "Účet nelze přehrát od první posloupnosti v časovém pořadí.", "CreditAccount", account.Id);
        if (account.Id == Guid.Empty || account.OwnerId == Guid.Empty)
        {
            return false;
        }

        var ordered = history.OrderBy(item => item.Sequence);
        var serviceSplits = new Dictionary<Guid, AccountingFunding>();
        var rowSplits = new List<(Guid Id, AccountingFundingMovement Split)>();
        var balance = default(AccountingFunding);
        var opening = balance;
        var incoming = balance;
        var consumed = balance;
        var restored = balance;
        var returned = balance;
        long sequence = 0;
        DateTimeOffset previous = DateTimeOffset.MinValue;
        foreach (var item in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.OperationId == Guid.Empty || item.Sequence != ++sequence || item.RecordedAt < previous ||
                !TrySigned(item, out var signed))
            {
                return false;
            }
            previous = item.RecordedAt;
            if (!origins.TrySplit(account, item, signed, balance, serviceSplits, out var split, out var reason))
            {
                issue = new("ALLOCATION_ORIGIN", reason, "CreditMovement", item.OperationId, signed);
                return false;
            }
            if (split.After.Historical < 0 || split.After.Other < 0 || split.After.Total != item.BalanceAfterMinorUnits)
            {
                issue = new("ALLOCATION_BALANCE", "Doložené zdroje krytí nestačí nebo nesouhlasí s ledgerem.",
                    "CreditMovement", item.OperationId, signed);
                return false;
            }

            balance = split.After;
            if (item.RecordedAt < data.Period.From)
            {
                opening = balance;
                continue;
            }

            incoming += split.Incoming;
            consumed += split.Consumed;
            restored += split.Restored;
            returned += split.CardReturned;
            rowSplits.Add((item.OperationId, split));
        }

        funding = new(opening, incoming, consumed, restored, returned, balance);
        foreach (var (id, split) in rowSplits)
        {
            output.Add(id, split);
        }
        return true;
    }

    private sealed class FundingOrigins(
        AccountingReportBuilder evidence, Dictionary<Guid, AccountingCardRow> payments,
        Dictionary<Guid, AccountingCardRow> cardReturns)
    {
        private readonly Dictionary<Guid, LegacySafeQCreditTransferEntity> _safeQ =
            evidence.Snapshot.SafeQTransfers.ToDictionary(row => row.CommandId);
        private readonly HashSet<Guid> _manual = evidence.Snapshot.ManualTopUps.Select(row => row.CommandId).ToHashSet();
        private readonly HashSet<Guid> _adjustments = evidence.Snapshot.Adjustments.Select(row => row.CommandId).ToHashSet();
        private readonly Dictionary<Guid, SettlementReturnEntity> _returns = evidence.Snapshot.Returns.ToDictionary(row => row.Id);
        private readonly ILookup<Guid?, PrintReservationEntity> _prints = evidence.Snapshot.Prints.ToLookup(row => row.DebitOperationId);
        private readonly HashSet<Guid> _attention = evidence.Snapshot.Recoveries
            .Where(row => row.State == (int)PaymentReconciliationState.RequiresAttention).Select(row => row.PaymentId).ToHashSet();

        public bool TrySplit(CreditAccountEntity account, CreditMovementEntity item, long signed, AccountingFunding before,
            Dictionary<Guid, AccountingFunding> services, out AccountingFundingMovement split, out string reason)
        {
            var id = item.OperationId;
            var safeQ = _safeQ.GetValueOrDefault(id);
            var settlementReturn = _returns.GetValueOrDefault(id);
            var prints = _prints[id].Take(2).ToArray();
            var job = evidence._jobs.GetValueOrDefault(id);
            var payment = payments.GetValueOrDefault(id);
            var cardReturn = cardReturns.GetValueOrDefault(id);
            var kinds = (safeQ is null ? 0 : 1) + (settlementReturn is null ? 0 : 1) + (prints.Length == 0 ? 0 : 1) +
                (job is null ? 0 : 1) + (evidence._payments.ContainsKey(id) ? 1 : 0) +
                (_manual.Contains(id) ? 1 : 0) + (_adjustments.Contains(id) ? 1 : 0);

            split = null!;
            reason = "Původ krytí kreditního pohybu nelze jednoznačně ověřit.";
            if (kinds != 1)
            {
                return false;
            }
            if (_manual.Contains(id) || _adjustments.Contains(id))
            {
                reason = "Pro ruční dobití nebo korekci chybí schválené účetní pravidlo financování.";
                return false;
            }

            var incoming = default(AccountingFunding);
            var consumed = default(AccountingFunding);
            var restored = default(AccountingFunding);
            var returned = default(AccountingFunding);
            Guid? original = null;
            if (safeQ is not null && IsVerifiedSafeQ(safeQ, account, item, signed))
            {
                incoming = new(signed, 0);
            }
            else if (payment is { Wallet: true } && payment.At < evidence.Snapshot.Cutoff && !_attention.Contains(id))
            {
                incoming = new(0, signed);
            }
            else if (cardReturn is { Wallet: true } && !_attention.Contains(cardReturn.PaymentId) &&
                evidence._movements[cardReturn.PaymentId].AccountId == account.Id &&
                evidence._movements[cardReturn.PaymentId].Sequence < item.Sequence)
            {
                original = cardReturn.PaymentId;
                returned = new(0, -signed);
            }
            else if (settlementReturn is not null && settlementReturn.CompletedAt < evidence.Snapshot.Cutoff &&
                evidence.IsCreditJobReturn(settlementReturn) && settlementReturn.JobId is { } originalJob &&
                services.Remove(originalJob, out restored) && restored.Total == signed)
            {
                original = originalJob;
            }
            else if ((job is not null && evidence.IsCreditJob(job)) ||
                (prints is [var print] && MatchesPrint(print, item)))
            {
                var historic = Math.Min(before.Historical, -signed);
                consumed = new(historic, checked(-signed - historic));
                if (job is not null)
                {
                    services.Add(id, consumed);
                }
            }
            else
            {
                return false;
            }

            split = new(before, before + incoming - consumed + restored - returned, incoming, consumed, restored, returned, original);
            return true;
        }

        public static bool IsVerifiedSafeQ(LegacySafeQCreditTransferEntity row, CreditAccountEntity account,
            CreditMovementEntity movement, long amount) =>
            row.OwnerId == account.OwnerId && row.AdministratorUserId != Guid.Empty &&
            row.AcceptedAt <= movement.RecordedAt && amount == row.AmountMinorUnits &&
            amount > 0 && amount <= FinancialAmountPolicy.LegacySafeQCreditTransfer.MaximumMinorUnits &&
            !string.IsNullOrWhiteSpace(row.SafeQUserId) && row.SafeQUserId.Length <= LegacySafeQCreditTransferCommand.SafeQUserIdMaxLength &&
            row.SnapshotSha256 is { Length: LegacySafeQCreditTransferCommand.SnapshotSha256Length } &&
            row.SnapshotSha256.All(Uri.IsHexDigit);
    }
}
