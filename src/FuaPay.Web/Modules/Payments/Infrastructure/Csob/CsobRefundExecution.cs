namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

// Application boundary for an already durably claimed refund. This is not a
// public HTTP endpoint and must never be used for automatic replay.
public interface ICsobRefundExecution
{
    Task<CsobPaymentRefundResult> ExecuteAsync(
        Guid attemptId,
        Guid settlementReturnId,
        Guid requestId,
        string payId,
        long? amountMinorUnits,
        CancellationToken cancellationToken = default);
}

internal interface ICsobVerifiedRefundClient
{
    Task<CsobVerifiedRefundObservation> RefundWithObservationAsync(
        string payId, long? amountMinorUnits, CancellationToken cancellationToken);
}

internal sealed class CsobRefundExecution(
    ICsobVerifiedRefundClient client,
    IServiceScopeFactory scopeFactory) : ICsobRefundExecution
{
    public async Task<CsobPaymentRefundResult> ExecuteAsync(
        Guid attemptId,
        Guid settlementReturnId,
        Guid requestId,
        string payId,
        long? amountMinorUnits,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(attemptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(settlementReturnId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(requestId, Guid.Empty);

        // Exactly one direct request. The client performs the original
        // signature, response identity, and freshness validation.
        var observation = await client.RefundWithObservationAsync(
            payId, amountMinorUnits, cancellationToken);
        if (observation.Result.ResultCode == 0 &&
            observation.Result.PaymentStatus is 9 or 10)
        {
            // The caller's financial transaction must not own this evidence
            // commit. A disconnect after verified response cannot discard it.
            // The store owns a bounded five-second budget, including COMMIT.
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ICsobRefundEvidenceStore>();
            await store.RecordAsync(attemptId, settlementReturnId, requestId,
                observation, CancellationToken.None);
        }

        // Do not continue the immediate financial path if evidence persistence
        // failed or was indeterminate. The existing caller handles uncertainty.
        return observation.Result;
    }
}
