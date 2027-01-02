using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

namespace FuaPay.DatabaseTests;

// Existing orchestration-only fixtures retain their synthetic gateway contract.
// Production registration uses CsobRefundExecution with real verified observations.
internal sealed class SyntheticRefundExecution(ICsobGatewayClient gateway) : ICsobRefundExecution
{
    public Task<CsobPaymentRefundResult> ExecuteAsync(
        Guid attemptId, Guid settlementReturnId, Guid requestId,
        string payId, long? amountMinorUnits, CancellationToken cancellationToken = default) =>
        gateway.RefundAsync(payId, amountMinorUnits, cancellationToken);
}
