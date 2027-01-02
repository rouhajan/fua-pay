using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuaPay.Web.BuildingBlocks.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AllowOutOfOrderCsobPaidEvidenceConflict : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.AddCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation",
                sql: "num_nonnulls(\n    paid_evidence_conflict_reason, paid_evidence_conflict_observed_at,\n    paid_evidence_conflict_result_code, paid_evidence_conflict_payment_status\n) = 0 OR (\n    paid_evidence_version IS NOT NULL AND\n    paid_evidence_conflict_reason IS NOT NULL AND\n    paid_evidence_conflict_observed_at IS NOT NULL AND\n    isfinite(paid_evidence_conflict_observed_at) AND\n    (\n        (paid_evidence_conflict_reason = 1 AND\n         paid_evidence_conflict_result_code IS NOT NULL AND\n         paid_evidence_conflict_payment_status IS NOT NULL AND\n         NOT (paid_evidence_conflict_result_code = 0 AND paid_evidence_conflict_payment_status IN (7, 8)))\n        OR\n        (paid_evidence_conflict_reason IN (2, 3, 4) AND\n         paid_evidence_conflict_result_code IS NULL AND paid_evidence_conflict_payment_status IS NULL)\n    )\n)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation");

            migrationBuilder.AddCheckConstraint(
                name: "ck_csob_reconciliation_paid_evidence_conflict",
                schema: "payments",
                table: "csob_payment_reconciliation",
                sql: "num_nonnulls(\n    paid_evidence_conflict_reason, paid_evidence_conflict_observed_at,\n    paid_evidence_conflict_result_code, paid_evidence_conflict_payment_status\n) = 0 OR (\n    paid_evidence_version IS NOT NULL AND\n    paid_evidence_conflict_reason IS NOT NULL AND\n    paid_evidence_conflict_observed_at IS NOT NULL AND\n    isfinite(paid_evidence_conflict_observed_at) AND\n    paid_evidence_conflict_observed_at >= paid_evidence_verified_at AND (\n        (paid_evidence_conflict_reason = 1 AND\n         paid_evidence_conflict_result_code IS NOT NULL AND\n         paid_evidence_conflict_payment_status IS NOT NULL AND\n         paid_evidence_conflict_result_code >= 0 AND paid_evidence_conflict_payment_status >= 0 AND\n         NOT (paid_evidence_conflict_result_code = 0 AND paid_evidence_conflict_payment_status IN (7, 8)))\n        OR\n        (paid_evidence_conflict_reason IN (2, 3, 4) AND\n         paid_evidence_conflict_result_code IS NULL AND paid_evidence_conflict_payment_status IS NULL)\n    )\n)");
        }
    }
}
