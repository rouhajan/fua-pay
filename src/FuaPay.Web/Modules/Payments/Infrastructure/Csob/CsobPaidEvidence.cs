using System.Globalization;

using FuaPay.Web.BuildingBlocks.Domain;
using FuaPay.Web.Modules.Payments.Domain;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

internal enum CsobPaidStatus
{
    AwaitingSettlement = 7,
    Settled = 8
}

// An application attestation from an already verified payment/status round trip.
// This type does not verify a signature and must not be populated from browser input.
internal sealed record CsobVerifiedPaidStatus
{
    public const short CurrentVersion = 1;
    public const int FingerprintLength = 64;

    public CsobVerifiedPaidStatus(
        string providerReference,
        CsobPaidStatus status,
        string responseDttm,
        DateTimeOffset requestStartedAt,
        DateTimeOffset responseReceivedAt,
        DateTimeOffset verifiedAt,
        string gatewayIdentity,
        string gatewayKeyFingerprint)
    {
        ProviderReference = CsobPayId.RequireCanonical(providerReference);
        if (status is not (CsobPaidStatus.AwaitingSettlement or CsobPaidStatus.Settled))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        if (!DateTime.TryParseExact(
            responseDttm, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new ArgumentException("Invalid signed response timestamp.", nameof(responseDttm));
        }

        if (requestStartedAt == default || requestStartedAt > responseReceivedAt || responseReceivedAt > verifiedAt)
        {
            throw new ArgumentException("Invalid verification time sequence.", nameof(requestStartedAt));
        }

        Status = status;
        ResponseDttm = responseDttm;
        RequestStartedAt = requestStartedAt.ToUniversalTime();
        ResponseReceivedAt = responseReceivedAt.ToUniversalTime();
        VerifiedAt = verifiedAt.ToUniversalTime();
        GatewayIdentity = RequireFingerprint(gatewayIdentity, nameof(gatewayIdentity));
        GatewayKeyFingerprint = RequireFingerprint(gatewayKeyFingerprint, nameof(gatewayKeyFingerprint));
    }

    public string ProviderReference { get; }
    public CsobPaidStatus Status { get; }
    public int ResultCode => 0;
    public string ResponseDttm { get; }
    public DateTimeOffset RequestStartedAt { get; }
    public DateTimeOffset ResponseReceivedAt { get; }
    public DateTimeOffset VerifiedAt { get; }

    // SHA-256 identifiers for API environment + merchant and for the verifying public key.
    public string GatewayIdentity { get; }
    public string GatewayKeyFingerprint { get; }

    private static string RequireFingerprint(string value, string parameterName)
    {
        if (value is null || value.Length != FingerprintLength ||
            !value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new ArgumentException("Expected a lowercase SHA-256 identifier.", parameterName);
        }

        return value;
    }
}

internal sealed record CsobPaidEvidence(
    Guid PaymentId,
    long OrderNumber,
    Guid InitiationCorrelationId,
    PaymentPurposeType Purpose,
    Money ExpectedAmount,
    CsobVerifiedPaidStatus Observation)
{
    public PaymentProvider Provider => PaymentProvider.Csob;
}

internal enum CsobPaidEvidenceConflictReason
{
    ContradictoryVerifiedStatus = 1,
    IncompatibleLocalState = 2,
    GatewayAuthorityChanged = 3,
    LocalBindingChanged = 4
}

internal sealed record CsobPaidEvidenceConflict
{
    public CsobPaidEvidenceConflict(
        CsobPaidEvidenceConflictReason reason,
        DateTimeOffset observedAt,
        int? resultCode = null,
        int? paymentStatus = null)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        if (observedAt == default)
        {
            throw new ArgumentOutOfRangeException(nameof(observedAt));
        }

        var hasValidContradiction = resultCode.HasValue && paymentStatus.HasValue &&
            !(resultCode == 0 && paymentStatus is 7 or 8);
        if (reason == CsobPaidEvidenceConflictReason.ContradictoryVerifiedStatus
            ? !hasValidContradiction
            : resultCode.HasValue || paymentStatus.HasValue)
        {
            throw new ArgumentException("Conflict reason and bank result do not match.");
        }

        Reason = reason;
        ObservedAt = observedAt.ToUniversalTime();
        ResultCode = resultCode;
        PaymentStatus = paymentStatus;
    }

    public CsobPaidEvidenceConflictReason Reason { get; }
    // Local detection time. A previously observed status can be discovered out of order.
    public DateTimeOffset ObservedAt { get; }
    public int? ResultCode { get; }
    public int? PaymentStatus { get; }
}

internal sealed record CsobPaidEvidenceState(
    CsobPaidEvidence FirstEvidence,
    CsobPaidEvidenceConflict? UnresolvedConflict);

internal interface ICsobPaidEvidenceStore
{
    Task<CsobPaidEvidenceState?> FindAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default);

    Task<CsobPaidEvidenceState> RecordAsync(
        Guid paymentId,
        CsobVerifiedPaidStatus observation,
        CancellationToken cancellationToken = default);

    Task<CsobPaidEvidenceState> RecordConflictAsync(
        Guid paymentId,
        string providerReference,
        CsobPaidEvidenceConflict conflict,
        CancellationToken cancellationToken = default);
}
