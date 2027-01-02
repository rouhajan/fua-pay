namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

// Application attestation about one direct, verified refund response.
// It is not a bank-issued operation ID, a signed refund amount, or permission to replay.
internal sealed class CsobVerifiedRefundObservation(
    CsobPaymentRefundResult result,
    long? requestedAmountMinorUnits,
    string requestDttm,
    string responseDttm,
    DateTimeOffset requestStartedAt,
    DateTimeOffset responseReceivedAt,
    DateTimeOffset verifiedAt,
    string gatewayIdentity,
    string gatewayKeyFingerprint)
{
    public CsobPaymentRefundResult Result { get; } = result;
    public long? RequestedAmountMinorUnits { get; } = requestedAmountMinorUnits;
    public string RequestDttm { get; } = requestDttm;
    public string ResponseDttm { get; } = responseDttm;
    public DateTimeOffset RequestStartedAt { get; } = requestStartedAt.ToUniversalTime();
    public DateTimeOffset ResponseReceivedAt { get; } = responseReceivedAt.ToUniversalTime();
    public DateTimeOffset VerifiedAt { get; } = verifiedAt.ToUniversalTime();
    public string GatewayIdentity { get; } = gatewayIdentity;
    public string GatewayKeyFingerprint { get; } = gatewayKeyFingerprint;
}
