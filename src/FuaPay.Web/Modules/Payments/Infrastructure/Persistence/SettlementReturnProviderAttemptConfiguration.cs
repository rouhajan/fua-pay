using FuaPay.Web.Modules.Payments.Domain;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class SettlementReturnProviderAttemptConfiguration :
    IEntityTypeConfiguration<SettlementReturnProviderAttemptEntity>
{
    internal const string PrimaryKeyConstraint =
        "pk_payments_return_provider_attempts";

    internal const string AttemptSequenceUniqueConstraint =
        "uq_payments_return_provider_attempts_sequence";

    public void Configure(
        EntityTypeBuilder<SettlementReturnProviderAttemptEntity> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable(
            "settlement_return_provider_attempts",
            "payments",
            table =>
            {
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_id_not_empty",
                    "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_return_not_empty",
                    "settlement_return_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_provider_valid",
                    "provider IN (1, 2)");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_operation_valid",
                    "operation IN (1, 2)");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_reference_not_blank",
                    "length(btrim(provider_reference)) > 0");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_state_valid",
                    "state IN (1, 2, 3, 4, 5)");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_timestamps_ordered",
                    "updated_at >= created_at AND " +
                    "(started_at IS NULL OR (started_at >= created_at AND updated_at >= started_at)) AND " +
                    "(finished_at IS NULL OR (finished_at >= created_at AND updated_at >= finished_at AND " +
                    "(started_at IS NULL OR finished_at >= started_at)))");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_state_consistent",
                    "(state = 1 AND started_at IS NULL AND finished_at IS NULL AND updated_at = created_at) OR " +
                    "(state = 2 AND started_at IS NOT NULL AND finished_at IS NULL AND updated_at = started_at) OR " +
                    "(state = 3 AND started_at IS NOT NULL AND finished_at IS NOT NULL AND updated_at = finished_at) OR " +
                    "(state = 4 AND finished_at IS NOT NULL AND updated_at = finished_at) OR " +
                    "(state = 5 AND started_at IS NOT NULL AND finished_at IS NULL AND updated_at >= started_at)");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_diagnostic_consistent",
                    "(state IN (4, 5) AND diagnostic IS NOT NULL AND length(btrim(diagnostic)) > 0) OR " +
                    "(state IN (1, 2) AND diagnostic IS NULL) OR state = 3");
                table.HasCheckConstraint(
                    "ck_payments_return_attempts_refund_evidence",
                    "num_nonnulls(refund_evidence_version, refund_evidence_request_id, refund_evidence_original_payment_id, refund_evidence_administrator_user_id, refund_evidence_amount_minor_units, refund_evidence_is_partial, refund_evidence_provider_reference, refund_evidence_result_code, refund_evidence_payment_status, refund_evidence_request_dttm, refund_evidence_response_dttm, refund_evidence_request_started_at, refund_evidence_response_received_at, refund_evidence_verified_at, refund_evidence_gateway_identity, refund_evidence_gateway_key_fingerprint) = 0 OR (num_nonnulls(refund_evidence_version, refund_evidence_request_id, refund_evidence_original_payment_id, refund_evidence_administrator_user_id, refund_evidence_amount_minor_units, refund_evidence_is_partial, refund_evidence_provider_reference, refund_evidence_result_code, refund_evidence_payment_status, refund_evidence_request_dttm, refund_evidence_response_dttm, refund_evidence_request_started_at, refund_evidence_response_received_at, refund_evidence_verified_at, refund_evidence_gateway_identity, refund_evidence_gateway_key_fingerprint) = 16 AND refund_evidence_version = 1 AND provider = 2 AND operation = 2 AND state <> 1 AND refund_evidence_request_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_original_payment_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_administrator_user_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_amount_minor_units > 0 AND refund_evidence_provider_reference = provider_reference AND length(btrim(refund_evidence_provider_reference)) > 0 AND refund_evidence_result_code = 0 AND refund_evidence_payment_status IN (9, 10) AND refund_evidence_request_dttm ~ '^[0-9]{14}$' AND refund_evidence_response_dttm ~ '^[0-9]{14}$' AND isfinite(refund_evidence_request_started_at) AND isfinite(refund_evidence_response_received_at) AND isfinite(refund_evidence_verified_at) AND started_at IS NOT NULL AND started_at <= refund_evidence_request_started_at AND refund_evidence_request_started_at <= refund_evidence_response_received_at AND refund_evidence_response_received_at <= refund_evidence_verified_at AND refund_evidence_gateway_identity ~ '^[0-9a-f]{64}$' AND refund_evidence_gateway_key_fingerprint ~ '^[0-9a-f]{64}$')");
                table.HasCheckConstraint(
                    "ck_payments_return_provider_attempts_version_positive",
                    "version > 0");
            });

        builder.HasKey(item => item.Id)
            .HasName(PrimaryKeyConstraint);

        builder.Property(item => item.Id)
            .HasColumnName("id")
            .ValueGeneratedNever();
        builder.Property(item => item.SettlementReturnId)
            .HasColumnName("settlement_return_id")
            .IsRequired();
        builder.Property(item => item.Provider)
            .HasColumnName("provider")
            .IsRequired();
        builder.Property(item => item.Operation)
            .HasColumnName("operation")
            .IsRequired();
        builder.Property(item => item.ProviderReference)
            .HasColumnName("provider_reference")
            .HasMaxLength(PaymentProviderReference.MaxLength)
            .IsRequired();
        builder.Property(item => item.State)
            .HasColumnName("state")
            .IsRequired();
        builder.Property(item => item.Diagnostic)
            .HasColumnName("diagnostic")
            .HasMaxLength(
                SettlementReturnProviderAttempt.MaximumDiagnosticLength);
        builder.Property(item => item.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();
        builder.Property(item => item.UpdatedAt)
            .HasColumnName("updated_at")
            .IsRequired();
        builder.Property(item => item.StartedAt)
            .HasColumnName("started_at");
        builder.Property(item => item.FinishedAt)
            .HasColumnName("finished_at");
        builder.Property(item => item.RefundEvidenceVersion)
            .HasColumnName("refund_evidence_version");
        builder.Property(item => item.RefundEvidenceRequestId)
            .HasColumnName("refund_evidence_request_id");
        builder.Property(item => item.RefundEvidenceOriginalPaymentId)
            .HasColumnName("refund_evidence_original_payment_id");
        builder.Property(item => item.RefundEvidenceAdministratorUserId)
            .HasColumnName("refund_evidence_administrator_user_id");
        builder.Property(item => item.RefundEvidenceAmountMinorUnits)
            .HasColumnName("refund_evidence_amount_minor_units");
        builder.Property(item => item.RefundEvidenceIsPartial)
            .HasColumnName("refund_evidence_is_partial");
        builder.Property(item => item.RefundEvidenceProviderReference)
            .HasColumnName("refund_evidence_provider_reference")
            .HasMaxLength(15);
        builder.Property(item => item.RefundEvidenceResultCode)
            .HasColumnName("refund_evidence_result_code");
        builder.Property(item => item.RefundEvidencePaymentStatus)
            .HasColumnName("refund_evidence_payment_status");
        builder.Property(item => item.RefundEvidenceRequestDttm)
            .HasColumnName("refund_evidence_request_dttm")
            .HasMaxLength(14);
        builder.Property(item => item.RefundEvidenceResponseDttm)
            .HasColumnName("refund_evidence_response_dttm")
            .HasMaxLength(14);
        builder.Property(item => item.RefundEvidenceRequestStartedAt)
            .HasColumnName("refund_evidence_request_started_at");
        builder.Property(item => item.RefundEvidenceResponseReceivedAt)
            .HasColumnName("refund_evidence_response_received_at");
        builder.Property(item => item.RefundEvidenceVerifiedAt)
            .HasColumnName("refund_evidence_verified_at");
        builder.Property(item => item.RefundEvidenceGatewayIdentity)
            .HasColumnName("refund_evidence_gateway_identity")
            .HasMaxLength(64);
        builder.Property(item => item.RefundEvidenceGatewayKeyFingerprint)
            .HasColumnName("refund_evidence_gateway_key_fingerprint")
            .HasMaxLength(64);
        builder.Property(item => item.Version)
            .HasColumnName("version")
            .IsConcurrencyToken()
            .IsRequired();

        builder.HasOne<SettlementReturnEntity>()
            .WithMany()
            .HasForeignKey(item => item.SettlementReturnId)
            .OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName(
                "fk_payments_return_provider_attempts_settlement_return");

        builder.HasIndex(item => item.SettlementReturnId)
            .IsUnique()
            .HasFilter("state IN (1, 2, 3, 5)")
            .HasDatabaseName(AttemptSequenceUniqueConstraint);

        builder.HasIndex(
                item => new
                {
                    item.SettlementReturnId,
                    item.CreatedAt,
                    item.Id
                })
            .HasDatabaseName(
                "ix_payments_return_provider_attempts_history");
    }
}
