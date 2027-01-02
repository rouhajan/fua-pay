using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuaPay.Web.BuildingBlocks.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCsobPaidPaymentEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "paid_evidence_amount_minor_units",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paid_evidence_conflict_observed_at",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_conflict_payment_status",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_conflict_reason",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_conflict_result_code",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paid_evidence_gateway_identity",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paid_evidence_gateway_key_fingerprint",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "paid_evidence_initiation_correlation_id",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "paid_evidence_order_number",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_payment_status",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paid_evidence_provider_reference",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "character varying(15)",
                maxLength: 15,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_purpose",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paid_evidence_request_started_at",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "paid_evidence_response_dttm",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "character varying(14)",
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paid_evidence_response_received_at",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "paid_evidence_result_code",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paid_evidence_verified_at",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "paid_evidence_version",
                schema: "payments",
                table: "csob_payment_reconciliation",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence",
                schema: "payments",
                table: "csob_payment_reconciliation",
                sql: "num_nonnulls(\n    paid_evidence_version, paid_evidence_provider_reference, paid_evidence_order_number,\n    paid_evidence_initiation_correlation_id, paid_evidence_purpose, paid_evidence_amount_minor_units,\n    paid_evidence_result_code, paid_evidence_payment_status, paid_evidence_response_dttm,\n    paid_evidence_request_started_at, paid_evidence_response_received_at, paid_evidence_verified_at,\n    paid_evidence_gateway_identity, paid_evidence_gateway_key_fingerprint\n) = 0 OR (\n    num_nonnulls(\n        paid_evidence_version, paid_evidence_provider_reference, paid_evidence_order_number,\n        paid_evidence_initiation_correlation_id, paid_evidence_purpose, paid_evidence_amount_minor_units,\n        paid_evidence_result_code, paid_evidence_payment_status, paid_evidence_response_dttm,\n        paid_evidence_request_started_at, paid_evidence_response_received_at, paid_evidence_verified_at,\n        paid_evidence_gateway_identity, paid_evidence_gateway_key_fingerprint\n    ) = 14 AND\n    paid_evidence_version = 1 AND provider_reference IS NOT NULL AND\n    paid_evidence_provider_reference = provider_reference AND\n    btrim(paid_evidence_provider_reference) = paid_evidence_provider_reference AND\n    length(paid_evidence_provider_reference) BETWEEN 1 AND 15 AND\n    paid_evidence_order_number BETWEEN 1 AND 9999999999 AND\n    paid_evidence_initiation_correlation_id <> '00000000-0000-0000-0000-000000000000'::uuid AND\n    paid_evidence_purpose IN (1, 2) AND paid_evidence_amount_minor_units > 0 AND\n    paid_evidence_result_code = 0 AND paid_evidence_payment_status IN (7, 8) AND\n    paid_evidence_response_dttm ~ '^[0-9]{14}$' AND\n    isfinite(paid_evidence_request_started_at) AND isfinite(paid_evidence_response_received_at) AND\n    isfinite(paid_evidence_verified_at) AND\n    paid_evidence_request_started_at <= paid_evidence_response_received_at AND\n    paid_evidence_response_received_at <= paid_evidence_verified_at AND\n    paid_evidence_verified_at >= created_at AND\n    paid_evidence_gateway_identity ~ '^[0-9a-f]{64}$' AND\n    paid_evidence_gateway_key_fingerprint ~ '^[0-9a-f]{64}$'\n)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation",
                sql: "num_nonnulls(\n    paid_evidence_conflict_reason, paid_evidence_conflict_observed_at,\n    paid_evidence_conflict_result_code, paid_evidence_conflict_payment_status\n) = 0 OR (\n    paid_evidence_version IS NOT NULL AND\n    paid_evidence_conflict_reason IS NOT NULL AND\n    paid_evidence_conflict_observed_at IS NOT NULL AND\n    isfinite(paid_evidence_conflict_observed_at) AND\n    paid_evidence_conflict_observed_at >= paid_evidence_verified_at AND (\n        (paid_evidence_conflict_reason = 1 AND\n         paid_evidence_conflict_result_code IS NOT NULL AND\n         paid_evidence_conflict_payment_status IS NOT NULL AND\n         paid_evidence_conflict_result_code >= 0 AND paid_evidence_conflict_payment_status >= 0 AND\n         NOT (paid_evidence_conflict_result_code = 0 AND paid_evidence_conflict_payment_status IN (7, 8)))\n        OR\n        (paid_evidence_conflict_reason IN (2, 3, 4) AND\n         paid_evidence_conflict_result_code IS NULL AND paid_evidence_conflict_payment_status IS NULL)\n    )\n)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_amount_minor_units",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_conflict_observed_at",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_conflict_payment_status",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_conflict_reason",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_conflict_result_code",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_gateway_identity",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_gateway_key_fingerprint",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_initiation_correlation_id",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_order_number",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_payment_status",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_provider_reference",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_purpose",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_request_started_at",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_response_dttm",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_response_received_at",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_result_code",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_verified_at",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.DropColumn(
                name: "paid_evidence_version",
                schema: "payments",
                table: "csob_payment_reconciliation");
        }
    }
}
