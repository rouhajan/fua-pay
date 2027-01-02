namespace FuaPay.Web.Modules.Reporting.Application;

internal sealed record AccountingStatementAmounts(DateOnly StatementDate, long[] Noncash);

internal static class AccountingStatement
{
    public static readonly string[] CentreCells = ["G24", "G25", "G26", "G27"];

    public static AccountingStatementAmounts? Build(AccountingReport report,
        IReadOnlyDictionary<string, Guid?>? mapping, List<AccountingProblem> issues)
    {
        if (!report.Period.IsClosedMonth(report.CapturedAt) || report.Cutoff != report.Period.Until)
        {
            issues.Add(new("STATEMENT_PERIOD", "Hlášení vyžaduje celý uzavřený měsíc.", "Hlášení tržeb"));
        }
        if (!report.Allocation.Complete || report.CardAmountsIncomplete)
        {
            issues.Add(new("STATEMENT_EVIDENCE", "Rozúčtování nebo karetní podklady nejsou úplné.", "Hlášení tržeb"));
        }
        var units = report.Units.ToLookup(item => item.Id);
        if (mapping is null || mapping.Count != CentreCells.Length ||
            CentreCells.Any(cell => !mapping.TryGetValue(cell, out var id) || id is null || id == Guid.Empty ||
                units[id.Value].Count() != 1 || string.IsNullOrWhiteSpace(units[id.Value].Single().Code)) ||
            mapping.Values.Distinct().Count() != CentreCells.Length ||
            report.Allocation.Events.Values.Any(item => item.UnitId is null || !mapping.Values.Contains(item.UnitId)))
        {
            issues.Add(new("STATEMENT_CENTRES", "Řádky hlášení nemají úplné a jednoznačné přiřazení středisek.",
                "Konfigurace"));
        }

        if (issues.Count != 0)
        {
            return null;
        }

        try
        {
            var byUnit = report.Allocation.Events.Values.ToLookup(item => item.UnitId);
            var noncash = CentreCells.Select(cell => byUnit[mapping![cell]].Sum(item => item.Entitlement!.Value))
                .Append(report.Allocation.NetOtherChange).ToArray();
            if (noncash.Sum() == report.NetCard && noncash.Append(report.NetCard)
                .All(amount => amount is >= -999_999_999_999_999L and <= 999_999_999_999_999L))
            {
                return new(DateOnly.FromDateTime(AccountingPeriod.Local(report.CapturedAt)), noncash);
            }
        }
        catch (OverflowException)
        {
            // The diagnostic workbook can still show the independent financial totals.
        }

        issues.Add(new("STATEMENT_IDENTITY", "Čistý karetní objem nesouhlasí s nároky středisek a změnou ostatního kreditu.",
            "Hlášení tržeb"));
        return null;
    }
}
