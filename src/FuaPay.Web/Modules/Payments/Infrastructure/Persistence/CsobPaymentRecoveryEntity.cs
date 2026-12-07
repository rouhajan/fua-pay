namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class CsobPaymentRecoveryEntity
{
    public Guid PaymentId { get; set; }

    public string? ProviderReference { get; set; }

    public int State { get; set; }

    public int AttemptCount { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public Guid? LeaseToken { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    public DateTimeOffset? LastBrowserReturnAt { get; set; }

    public string? VerifiedExpiryReturnDttm { get; set; }

    public int? VerifiedExpiryResultCode { get; set; }

    public int? VerifiedExpiryPaymentStatus { get; set; }

    public string? VerifiedExpiryTextToSign { get; set; }

    public string? VerifiedExpirySignature { get; set; }

    public DateTimeOffset? VerifiedExpiryObservedAt { get; set; }

    public int? LastGatewayPaymentStatus { get; set; }

    public int? LastResultCode { get; set; }

    public string? LastError { get; set; }

    public short? PaidEvidenceVersion { get; set; }

    public string? PaidEvidenceProviderReference { get; set; }

    public long? PaidEvidenceOrderNumber { get; set; }

    public Guid? PaidEvidenceInitiationCorrelationId { get; set; }

    public int? PaidEvidencePurpose { get; set; }

    public long? PaidEvidenceAmountMinorUnits { get; set; }

    public int? PaidEvidenceResultCode { get; set; }

    public int? PaidEvidencePaymentStatus { get; set; }

    public string? PaidEvidenceResponseDttm { get; set; }

    public DateTimeOffset? PaidEvidenceRequestStartedAt { get; set; }

    public DateTimeOffset? PaidEvidenceResponseReceivedAt { get; set; }

    public DateTimeOffset? PaidEvidenceVerifiedAt { get; set; }

    public string? PaidEvidenceGatewayIdentity { get; set; }

    public string? PaidEvidenceGatewayKeyFingerprint { get; set; }

    public int? PaidEvidenceConflictReason { get; set; }

    public DateTimeOffset? PaidEvidenceConflictObservedAt { get; set; }

    public int? PaidEvidenceConflictResultCode { get; set; }

    public int? PaidEvidenceConflictPaymentStatus { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public long Version { get; set; }
}
