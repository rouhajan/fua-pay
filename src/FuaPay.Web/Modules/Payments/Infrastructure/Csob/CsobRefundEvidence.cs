using System.Globalization;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Csob;

// A local application attestation about one verified direct response.
// No raw signature, returned amount, or authority to repeat/complete a refund.
internal sealed record CsobRefundEvidence(
    Guid AttemptId,
    Guid SettlementReturnId,
    Guid RequestId,
    Guid OriginalPaymentId,
    Guid AdministratorUserId,
    long AmountMinorUnits,
    bool IsPartial,
    string ProviderReference,
    int ResultCode,
    int PaymentStatus,
    string RequestDttm,
    string ResponseDttm,
    DateTimeOffset RequestStartedAt,
    DateTimeOffset ResponseReceivedAt,
    DateTimeOffset VerifiedAt,
    string GatewayIdentity,
    string GatewayKeyFingerprint)
{
    internal const short CurrentVersion = 1;

    internal void Validate()
    {
        CsobPayId.RequireCanonical(ProviderReference);
        if (AttemptId == Guid.Empty || SettlementReturnId == Guid.Empty ||
            RequestId == Guid.Empty || OriginalPaymentId == Guid.Empty ||
            AdministratorUserId == Guid.Empty || AmountMinorUnits <= 0 ||
            ResultCode != 0 || PaymentStatus is not (9 or 10) ||
            !IsDttm(RequestDttm) || !IsDttm(ResponseDttm) ||
            RequestStartedAt == default ||
            RequestStartedAt > ResponseReceivedAt || ResponseReceivedAt > VerifiedAt ||
            !IsFingerprint(GatewayIdentity) || !IsFingerprint(GatewayKeyFingerprint))
        {
            throw new InvalidDataException("Invalid direct refund evidence.");
        }
    }

    private static bool IsDttm(string value) =>
        DateTime.TryParseExact(value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool IsFingerprint(string value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal interface ICsobRefundEvidenceStore
{
    Task<CsobRefundEvidence?> FindAsync(Guid attemptId, CancellationToken cancellationToken = default);

    Task<CsobRefundEvidence> RecordAsync(
        Guid attemptId,
        Guid settlementReturnId,
        Guid requestId,
        CsobVerifiedRefundObservation observation,
        CancellationToken cancellationToken = default);
}
