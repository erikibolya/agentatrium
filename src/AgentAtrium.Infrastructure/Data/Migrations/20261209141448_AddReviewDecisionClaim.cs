using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewDecisionClaim : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DecisionClaimToken",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DecisionClaimUntil",
                table: "TaskItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_tasks_decision_claim_until",
                table: "TaskItems",
                column: "DecisionClaimUntil",
                filter: "\"DecisionClaimUntil\" IS NOT NULL");

            // One durable decision per run is the last fence behind the per-task claim. The
            // claim and the task/run CAS already serialize decisions, so an installation with a
            // historical duplicate keeps working (the app never creates a new one) instead of
            // failing the deploy. A fresh or clean database gets the index.
            migrationBuilder.Sql("""
                DO $do$
                BEGIN
                    IF EXISTS (
                        SELECT 1
                        FROM "Approvals"
                        WHERE "Kind" = 'review.decision'
                        GROUP BY "RunId"
                        HAVING count(*) > 1)
                    THEN
                        RAISE WARNING 'ux_approvals_review_decision_run is not created: duplicate review.decision rows exist; the per-task decision claim still serializes new decisions.';
                    ELSE
                        CREATE UNIQUE INDEX "ux_approvals_review_decision_run"
                            ON "Approvals" ("RunId")
                            WHERE "Kind" = 'review.decision';
                    END IF;
                END
                $do$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS "ux_approvals_review_decision_run";
                """);

            migrationBuilder.DropIndex(
                name: "ix_tasks_decision_claim_until",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "DecisionClaimToken",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "DecisionClaimUntil",
                table: "TaskItems");
        }
    }
}
