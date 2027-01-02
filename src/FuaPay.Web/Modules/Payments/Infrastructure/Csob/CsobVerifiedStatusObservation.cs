namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

// Only the gateway's verified payment/status path creates this observation.
// A non-paid observation may inform conflict handling, but carries no paid evidence.
internal sealed class CsobVerifiedStatusObservation(
    string providerReference,
    int resultCode,
    int paymentStatus,
    string responseDttm,
    DateTimeOffset requestStartedAt,
    DateTimeOffset responseReceivedAt,
    DateTimeOffset verifiedAt,
    string gatewayIdentity,
    string gatewayKeyFingerprint)
{
    public string ProviderReference { get; } = providerReference;
    public int ResultCode { get; } = resultCode;
    public int PaymentStatus { get; } = paymentStatus;
    public string ResponseDttm { get; } = responseDttm;
    public DateTimeOffset RequestStartedAt { get; } = requestStartedAt.ToUniversalTime();
    public DateTimeOffset ResponseReceivedAt { get; } = responseReceivedAt.ToUniversalTime();
    public DateTimeOffset VerifiedAt { get; } = verifiedAt.ToUniversalTime();
    public string GatewayIdentity { get; } = gatewayIdentity;
    public string GatewayKeyFingerprint { get; } = gatewayKeyFingerprint;

    public CsobVerifiedPaidStatus? GetPaidEvidence() =>
        ResultCode == 0 && PaymentStatus is (int)CsobPaidStatus.AwaitingSettlement or (int)CsobPaidStatus.Settled
            ? new CsobVerifiedPaidStatus(
                ProviderReference,
                (CsobPaidStatus)PaymentStatus,
                ResponseDttm,
                RequestStartedAt,
                ResponseReceivedAt,
                VerifiedAt,
                GatewayIdentity,
                GatewayKeyFingerprint)
            : null;
}
