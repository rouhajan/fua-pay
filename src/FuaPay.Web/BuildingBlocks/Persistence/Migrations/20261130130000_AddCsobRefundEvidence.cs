using System;

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuaPay.Web.BuildingBlocks.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCsobRefundEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "refund_evidence_administrator_user_id",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "refund_evidence_amount_minor_units",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "refund_evidence_gateway_identity",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "refund_evidence_gateway_key_fingerprint",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "refund_evidence_is_partial",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "refund_evidence_original_payment_id",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "refund_evidence_payment_status",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "refund_evidence_provider_reference",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "character varying(15)",
                maxLength: 15,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "refund_evidence_request_dttm",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "character varying(14)",
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "refund_evidence_request_id",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refund_evidence_request_started_at",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "refund_evidence_response_dttm",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "character varying(14)",
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refund_evidence_response_received_at",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "refund_evidence_result_code",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "refund_evidence_verified_at",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "refund_evidence_version",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_payments_return_attempts_refund_evidence",
                schema: "payments",
                table: "settlement_return_provider_attempts",
                sql: "num_nonnulls(refund_evidence_version, refund_evidence_request_id, refund_evidence_original_payment_id, refund_evidence_administrator_user_id, refund_evidence_amount_minor_units, refund_evidence_is_partial, refund_evidence_provider_reference, refund_evidence_result_code, refund_evidence_payment_status, refund_evidence_request_dttm, refund_evidence_response_dttm, refund_evidence_request_started_at, refund_evidence_response_received_at, refund_evidence_verified_at, refund_evidence_gateway_identity, refund_evidence_gateway_key_fingerprint) = 0 OR (num_nonnulls(refund_evidence_version, refund_evidence_request_id, refund_evidence_original_payment_id, refund_evidence_administrator_user_id, refund_evidence_amount_minor_units, refund_evidence_is_partial, refund_evidence_provider_reference, refund_evidence_result_code, refund_evidence_payment_status, refund_evidence_request_dttm, refund_evidence_response_dttm, refund_evidence_request_started_at, refund_evidence_response_received_at, refund_evidence_verified_at, refund_evidence_gateway_identity, refund_evidence_gateway_key_fingerprint) = 16 AND refund_evidence_version = 1 AND provider = 2 AND operation = 2 AND state <> 1 AND refund_evidence_request_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_original_payment_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_administrator_user_id <> '00000000-0000-0000-0000-000000000000'::uuid AND refund_evidence_amount_minor_units > 0 AND refund_evidence_provider_reference = provider_reference AND length(btrim(refund_evidence_provider_reference)) > 0 AND refund_evidence_result_code = 0 AND refund_evidence_payment_status IN (9, 10) AND refund_evidence_request_dttm ~ '^[0-9]{14}$' AND refund_evidence_response_dttm ~ '^[0-9]{14}$' AND isfinite(refund_evidence_request_started_at) AND isfinite(refund_evidence_response_received_at) AND isfinite(refund_evidence_verified_at) AND started_at IS NOT NULL AND started_at <= refund_evidence_request_started_at AND refund_evidence_request_started_at <= refund_evidence_response_received_at AND refund_evidence_response_received_at <= refund_evidence_verified_at AND refund_evidence_gateway_identity ~ '^[0-9a-f]{64}$' AND refund_evidence_gateway_key_fingerprint ~ '^[0-9a-f]{64}$')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Evidence is financial history. Binary rollback must retain the additive schema.
            throw new NotSupportedException("Refund evidence migration is forward-only.");
        }
    }
}
