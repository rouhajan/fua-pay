namespace FuaPay.Web.Modules.Reporting.Application;

internal readonly record struct AccountingFunding(long Historical, long Other)
{
    public long Total => checked(Historical + Other);

    public static AccountingFunding operator +(AccountingFunding left, AccountingFunding right) =>
        new(checked(left.Historical + right.Historical), checked(left.Other + right.Other));

    public static AccountingFunding operator -(AccountingFunding left, AccountingFunding right) =>
        new(checked(left.Historical - right.Historical), checked(left.Other - right.Other));
}

internal sealed record AccountingFundingMovement(
    AccountingFunding Before, AccountingFunding After,
    AccountingFunding Incoming, AccountingFunding Consumed, AccountingFunding Restored,
    AccountingFunding CardReturned, Guid? OriginalOperationId);

internal sealed record AccountingFundingAccount(
    AccountingFunding Opening, AccountingFunding Incoming, AccountingFunding Consumed,
    AccountingFunding Restored, AccountingFunding CardReturned, AccountingFunding Closing);

internal sealed record AccountingAllocationEvent(
    Guid OperationId, Guid? UnitId, bool Classroom, long Gross, long Returned,
    long? Historical, long? HistoricalRestored, long? Entitlement, Guid? OriginalOperationId);

internal sealed record AccountingAllocation(
    IReadOnlyDictionary<Guid, AccountingFundingAccount> Accounts,
    IReadOnlyDictionary<Guid, AccountingFundingMovement> Movements,
    IReadOnlyDictionary<Guid, AccountingAllocationEvent> Events,
    AccountingProblem[] Problems)
{
    public bool Complete => Problems.Length == 0;
    public bool FundingComplete => Problems.All(item => item.Code is not
        ("ALLOCATION_HISTORY" or "ALLOCATION_ORIGIN" or "ALLOCATION_BALANCE"));
    public long NetOtherChange => Accounts.Values.Sum(item => checked(item.Closing.Other - item.Opening.Other));
}
