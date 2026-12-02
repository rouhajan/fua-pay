namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class SettlementReturnProviderAttemptEntity
{
    public Guid Id { get; set; }

    public Guid SettlementReturnId { get; set; }

    public int Provider { get; set; }

    public int Operation { get; set; }

    public string ProviderReference { get; set; } = string.Empty;

    public int State { get; set; }

    public string? Diagnostic { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public short? RefundEvidenceVersion { get; set; }

    public Guid? RefundEvidenceRequestId { get; set; }

    public Guid? RefundEvidenceOriginalPaymentId { get; set; }

    public Guid? RefundEvidenceAdministratorUserId { get; set; }

    public long? RefundEvidenceAmountMinorUnits { get; set; }

    public bool? RefundEvidenceIsPartial { get; set; }

    public string? RefundEvidenceProviderReference { get; set; }

    public int? RefundEvidenceResultCode { get; set; }

    public int? RefundEvidencePaymentStatus { get; set; }

    public string? RefundEvidenceRequestDttm { get; set; }

    public string? RefundEvidenceResponseDttm { get; set; }

    public DateTimeOffset? RefundEvidenceRequestStartedAt { get; set; }

    public DateTimeOffset? RefundEvidenceResponseReceivedAt { get; set; }

    public DateTimeOffset? RefundEvidenceVerifiedAt { get; set; }

    public string? RefundEvidenceGatewayIdentity { get; set; }

    public string? RefundEvidenceGatewayKeyFingerprint { get; set; }

    public long Version { get; set; }
}
