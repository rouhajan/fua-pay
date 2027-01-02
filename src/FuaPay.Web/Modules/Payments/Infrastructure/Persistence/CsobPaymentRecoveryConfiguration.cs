using FuaPay.Web.Modules.Payments.Domain;
using FuaPay.Web.Modules.Payments.Infrastructure.Csob;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FuaPay.Web.Modules.Payments.Infrastructure.Persistence;

internal sealed class CsobPaymentRecoveryConfiguration :
    IEntityTypeConfiguration<CsobPaymentRecoveryEntity>
{
    public void Configure(
        EntityTypeBuilder<CsobPaymentRecoveryEntity> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable(
            "csob_payment_reconciliation",
            "payments",
            table =>
            {
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_payment_not_empty",
                    "payment_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_reference_consistent",
                    "(provider_reference IS NULL AND state = 3) OR " +
                    "(provider_reference IS NOT NULL AND length(btrim(provider_reference)) > 0)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_state_valid",
                    "state IN (1, 2, 3, 4)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_attempt_count_valid",
                    "attempt_count >= 0");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_timestamps_ordered",
                    "updated_at >= created_at AND next_attempt_at >= created_at AND " +
                    "(last_attempt_at IS NULL OR last_attempt_at >= created_at) AND " +
                    "(last_browser_return_at IS NULL OR last_browser_return_at >= created_at) AND " +
                    "(completed_at IS NULL OR completed_at >= created_at)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_verified_expiry_consistent",
                    "(verified_expiry_return_dttm IS NULL AND " +
                    "verified_expiry_result_code IS NULL AND " +
                    "verified_expiry_payment_status IS NULL AND " +
                    "verified_expiry_text_to_sign IS NULL AND " +
                    "verified_expiry_signature IS NULL AND " +
                    "verified_expiry_observed_at IS NULL) OR " +
                    "(verified_expiry_return_dttm IS NOT NULL AND " +
                    "length(verified_expiry_return_dttm) = 14 AND " +
                    "verified_expiry_return_dttm ~ '^[0-9]{14}$' AND " +
                    "verified_expiry_result_code = 130 AND " +
                    "verified_expiry_payment_status = 6 AND " +
                    "verified_expiry_text_to_sign IS NOT NULL AND " +
                    "length(verified_expiry_text_to_sign) > 0 AND " +
                    "verified_expiry_signature IS NOT NULL AND " +
                    "length(verified_expiry_signature) > 0 AND " +
                    "verified_expiry_observed_at IS NOT NULL AND " +
                    "verified_expiry_observed_at >= created_at)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_paid_evidence",
                    """
                    num_nonnulls(
                        paid_evidence_version, paid_evidence_provider_reference, paid_evidence_order_number,
                        paid_evidence_initiation_correlation_id, paid_evidence_purpose, paid_evidence_amount_minor_units,
                        paid_evidence_result_code, paid_evidence_payment_status, paid_evidence_response_dttm,
                        paid_evidence_request_started_at, paid_evidence_response_received_at, paid_evidence_verified_at,
                        paid_evidence_gateway_identity, paid_evidence_gateway_key_fingerprint
                    ) = 0 OR (
                        num_nonnulls(
                            paid_evidence_version, paid_evidence_provider_reference, paid_evidence_order_number,
                            paid_evidence_initiation_correlation_id, paid_evidence_purpose, paid_evidence_amount_minor_units,
                            paid_evidence_result_code, paid_evidence_payment_status, paid_evidence_response_dttm,
                            paid_evidence_request_started_at, paid_evidence_response_received_at, paid_evidence_verified_at,
                            paid_evidence_gateway_identity, paid_evidence_gateway_key_fingerprint
                        ) = 14 AND
                        paid_evidence_version = 1 AND provider_reference IS NOT NULL AND
                        paid_evidence_provider_reference = provider_reference AND
                        btrim(paid_evidence_provider_reference) = paid_evidence_provider_reference AND
                        length(paid_evidence_provider_reference) BETWEEN 1 AND 15 AND
                        paid_evidence_order_number BETWEEN 1 AND 9999999999 AND
                        paid_evidence_initiation_correlation_id <> '00000000-0000-0000-0000-000000000000'::uuid AND
                        paid_evidence_purpose IN (1, 2) AND paid_evidence_amount_minor_units > 0 AND
                        paid_evidence_result_code = 0 AND paid_evidence_payment_status IN (7, 8) AND
                        paid_evidence_response_dttm ~ '^[0-9]{14}$' AND
                        isfinite(paid_evidence_request_started_at) AND isfinite(paid_evidence_response_received_at) AND
                        isfinite(paid_evidence_verified_at) AND
                        paid_evidence_request_started_at <= paid_evidence_response_received_at AND
                        paid_evidence_response_received_at <= paid_evidence_verified_at AND
                        paid_evidence_verified_at >= created_at AND
                        paid_evidence_gateway_identity ~ '^[0-9a-f]{64}$' AND
                        paid_evidence_gateway_key_fingerprint ~ '^[0-9a-f]{64}$'
                    )
                    """);
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_paid_evidence_conflict",
                    """
                    num_nonnulls(
                        paid_evidence_conflict_reason, paid_evidence_conflict_observed_at,
                        paid_evidence_conflict_result_code, paid_evidence_conflict_payment_status
                    ) = 0 OR (
                        paid_evidence_version IS NOT NULL AND
                        paid_evidence_conflict_reason IS NOT NULL AND
                        paid_evidence_conflict_observed_at IS NOT NULL AND
                        isfinite(paid_evidence_conflict_observed_at) AND
                        (
                            (paid_evidence_conflict_reason = 1 AND
                             paid_evidence_conflict_result_code IS NOT NULL AND
                             paid_evidence_conflict_payment_status IS NOT NULL AND
                             NOT (paid_evidence_conflict_result_code = 0 AND paid_evidence_conflict_payment_status IN (7, 8)))
                            OR
                            (paid_evidence_conflict_reason IN (2, 3, 4) AND
                             paid_evidence_conflict_result_code IS NULL AND paid_evidence_conflict_payment_status IS NULL)
                        )
                    )
                    """);
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_lease_consistent",
                    "(state = 2 AND lease_token IS NOT NULL AND lease_expires_at IS NOT NULL) OR " +
                    "(state <> 2 AND lease_token IS NULL AND lease_expires_at IS NULL)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_completion_consistent",
                    "(state = 4 AND completed_at IS NOT NULL) OR (state <> 4 AND completed_at IS NULL)");
                table.HasCheckConstraint(
                    "ck_csob_reconciliation_version_positive",
                    "version > 0");
            });

        builder.HasKey(item => item.PaymentId)
            .HasName("pk_csob_payment_reconciliation");

        builder.Property(item => item.PaymentId)
            .HasColumnName("payment_id")
            .ValueGeneratedNever();
        builder.Property(item => item.ProviderReference)
            .HasColumnName("provider_reference")
            .HasMaxLength(PaymentProviderReference.MaxLength);
        builder.Property(item => item.State)
            .HasColumnName("state")
            .IsRequired();
        builder.Property(item => item.AttemptCount)
            .HasColumnName("attempt_count")
            .IsRequired();
        builder.Property(item => item.NextAttemptAt)
            .HasColumnName("next_attempt_at")
            .IsRequired();
        builder.Property(item => item.LeaseToken)
            .HasColumnName("lease_token");
        builder.Property(item => item.LeaseExpiresAt)
            .HasColumnName("lease_expires_at");
        builder.Property(item => item.LastAttemptAt)
            .HasColumnName("last_attempt_at");
        builder.Property(item => item.LastBrowserReturnAt)
            .HasColumnName("last_browser_return_at");
        builder.Property(item => item.VerifiedExpiryReturnDttm)
            .HasColumnName("verified_expiry_return_dttm")
            .HasMaxLength(14);
        builder.Property(item => item.VerifiedExpiryResultCode)
            .HasColumnName("verified_expiry_result_code");
        builder.Property(item => item.VerifiedExpiryPaymentStatus)
            .HasColumnName("verified_expiry_payment_status");
        builder.Property(item => item.VerifiedExpiryTextToSign)
            .HasColumnName("verified_expiry_text_to_sign")
            .HasMaxLength(CsobVerifiedReturnEvidence.MaximumTextToSignLength);
        builder.Property(item => item.VerifiedExpirySignature)
            .HasColumnName("verified_expiry_signature")
            .HasMaxLength(CsobVerifiedReturnEvidence.MaximumSignatureLength);
        builder.Property(item => item.VerifiedExpiryObservedAt)
            .HasColumnName("verified_expiry_observed_at");
        builder.Property(item => item.LastGatewayPaymentStatus)
            .HasColumnName("last_gateway_payment_status");
        builder.Property(item => item.LastResultCode)
            .HasColumnName("last_result_code");
        builder.Property(item => item.LastError)
            .HasColumnName("last_error")
            .HasMaxLength(500);
        builder.Property(item => item.PaidEvidenceVersion)
            .HasColumnName("paid_evidence_version");
        builder.Property(item => item.PaidEvidenceProviderReference)
            .HasColumnName("paid_evidence_provider_reference")
            .HasMaxLength(CsobPayId.MaximumLength);
        builder.Property(item => item.PaidEvidenceOrderNumber)
            .HasColumnName("paid_evidence_order_number");
        builder.Property(item => item.PaidEvidenceInitiationCorrelationId)
            .HasColumnName("paid_evidence_initiation_correlation_id");
        builder.Property(item => item.PaidEvidencePurpose)
            .HasColumnName("paid_evidence_purpose");
        builder.Property(item => item.PaidEvidenceAmountMinorUnits)
            .HasColumnName("paid_evidence_amount_minor_units");
        builder.Property(item => item.PaidEvidenceResultCode)
            .HasColumnName("paid_evidence_result_code");
        builder.Property(item => item.PaidEvidencePaymentStatus)
            .HasColumnName("paid_evidence_payment_status");
        builder.Property(item => item.PaidEvidenceResponseDttm)
            .HasColumnName("paid_evidence_response_dttm")
            .HasMaxLength(14);
        builder.Property(item => item.PaidEvidenceRequestStartedAt)
            .HasColumnName("paid_evidence_request_started_at");
        builder.Property(item => item.PaidEvidenceResponseReceivedAt)
            .HasColumnName("paid_evidence_response_received_at");
        builder.Property(item => item.PaidEvidenceVerifiedAt)
            .HasColumnName("paid_evidence_verified_at");
        builder.Property(item => item.PaidEvidenceGatewayIdentity)
            .HasColumnName("paid_evidence_gateway_identity")
            .HasMaxLength(CsobVerifiedPaidStatus.FingerprintLength);
        builder.Property(item => item.PaidEvidenceGatewayKeyFingerprint)
            .HasColumnName("paid_evidence_gateway_key_fingerprint")
            .HasMaxLength(CsobVerifiedPaidStatus.FingerprintLength);
        builder.Property(item => item.PaidEvidenceConflictReason)
            .HasColumnName("paid_evidence_conflict_reason");
        builder.Property(item => item.PaidEvidenceConflictObservedAt)
            .HasColumnName("paid_evidence_conflict_observed_at");
        builder.Property(item => item.PaidEvidenceConflictResultCode)
            .HasColumnName("paid_evidence_conflict_result_code");
        builder.Property(item => item.PaidEvidenceConflictPaymentStatus)
            .HasColumnName("paid_evidence_conflict_payment_status");
        builder.Property(item => item.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();
        builder.Property(item => item.UpdatedAt)
            .HasColumnName("updated_at")
            .IsRequired();
        builder.Property(item => item.CompletedAt)
            .HasColumnName("completed_at");
        builder.Property(item => item.Version)
            .HasColumnName("version")
            .IsConcurrencyToken()
            .IsRequired();

        builder.HasOne<PaymentEntity>()
            .WithOne()
            .HasForeignKey<CsobPaymentRecoveryEntity>(
                item => item.PaymentId)
            .HasConstraintName("fk_csob_reconciliation_payment")
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(
                item => new
                {
                    item.State,
                    item.NextAttemptAt
                })
            .HasDatabaseName("ix_csob_reconciliation_due");

        builder.HasIndex(item => item.ProviderReference)
            .IsUnique()
            .HasFilter("provider_reference IS NOT NULL")
            .HasDatabaseName("uq_csob_reconciliation_reference");
    }
}
