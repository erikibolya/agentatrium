using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewCosts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ReviewCostUsd",
                table: "Runs",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateTable(
                name: "RunReviewCosts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    Tokens = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunReviewCosts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunReviewCosts_Runs_RunId",
                        column: x => x.RunId,
                        principalTable: "Runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_run_review_costs_run_session",
                table: "RunReviewCosts",
                columns: new[] { "RunId", "SessionId" },
                unique: true);

            // Backfill the historical reviewer evidence that already lives in review approval
            // payloads. One ledger row per distinct session, then the run column from the ledger,
            // keeps the new budget input equal to the payload evidence instead of starting at zero.
            migrationBuilder.Sql(
                """
                WITH review_costs AS (
                    SELECT
                        a."RunId",
                        a."PayloadJson"->'reviewer'->>'sessionId' AS "SessionId",
                        CASE
                            WHEN jsonb_typeof(a."PayloadJson"->'costUsd') = 'number'
                                THEN (a."PayloadJson"->>'costUsd')::numeric
                            ELSE 0
                        END AS "CostUsd",
                        CASE
                            WHEN jsonb_typeof(a."PayloadJson"->'tokens') = 'number'
                                THEN (a."PayloadJson"->>'tokens')::bigint
                            ELSE 0
                        END AS "Tokens",
                        a."CreatedAt"
                    FROM "Approvals" AS a
                    WHERE a."Kind" = 'review'
                )
                INSERT INTO "RunReviewCosts" ("Id", "RunId", "SessionId", "CostUsd", "Tokens", "CreatedAt")
                SELECT DISTINCT ON ("RunId", "SessionId")
                    gen_random_uuid(),
                    "RunId",
                    "SessionId",
                    ROUND("CostUsd", 4),
                    "Tokens",
                    "CreatedAt"
                FROM review_costs
                WHERE "CostUsd" > 0
                  AND COALESCE("SessionId", '') <> ''
                ORDER BY "RunId", "SessionId", "CreatedAt";

                UPDATE "Runs" AS r
                SET "ReviewCostUsd" = COALESCE(
                    (SELECT SUM(c."CostUsd") FROM "RunReviewCosts" AS c WHERE c."RunId" = r."Id"),
                    0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RunReviewCosts");

            migrationBuilder.DropColumn(
                name: "ReviewCostUsd",
                table: "Runs");
        }
    }
}
