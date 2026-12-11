using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectTeams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Role names become unique per scope instead of globally. A hand-edited database whose
            // roles already collide under lower(btrim(Name)) cannot be repaired silently, so the
            // migration names the collisions and stops before it changes anything.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE duplicate_names text;
                BEGIN
                    SELECT string_agg(name, ', ' ORDER BY name) INTO duplicate_names
                    FROM (
                        SELECT lower(btrim("Name")) AS name
                        FROM "Roles"
                        GROUP BY 1
                        HAVING COUNT(*) > 1
                    ) AS duplicates;

                    IF duplicate_names IS NOT NULL THEN
                        RAISE EXCEPTION 'Cannot scope role names: these role names collide after trimming and lower-casing: %. Rename one role of each pair and retry.', duplicate_names;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "IX_Roles_Name",
                table: "Roles");

            migrationBuilder.AddColumn<Guid>(
                name: "TeamId",
                table: "Roles",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TeamId",
                table: "Agents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Teams",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Slug = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Color = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: false),
                    Description = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Teams", x => x.Id);
                    table.UniqueConstraint("ux_teams_id_project", x => new { x.Id, x.ProjectId });
                    table.CheckConstraint("ck_teams_color", "\"Color\" ~ '^#[0-9a-f]{6}$'");
                    table.CheckConstraint("ck_teams_name", "\"Name\" <> ''");
                    table.CheckConstraint("ck_teams_slug", "\"Slug\" ~ '^[a-z0-9]+(-[a-z0-9]+)*$'");
                    table.ForeignKey(
                        name: "FK_Teams_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_roles_team_id",
                table: "Roles",
                column: "TeamId");

            migrationBuilder.CreateIndex(
                name: "ix_agents_team_id",
                table: "Agents",
                column: "TeamId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_TeamId_ProjectId",
                table: "Agents",
                columns: new[] { "TeamId", "ProjectId" });

            migrationBuilder.CreateIndex(
                name: "ix_teams_project_active",
                table: "Teams",
                column: "ProjectId",
                filter: "\"ArchivedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_teams_project_slug",
                table: "Teams",
                columns: new[] { "ProjectId", "Slug" },
                unique: true);

            // One default team per existing project. Existing roles stay in the shared library
            // (TeamId NULL) and every existing agent joins its own project's default team. The
            // deterministic project order only makes the statement and its log easy to reason about.
            migrationBuilder.Sql(
                """
                INSERT INTO "Teams" ("Id", "ProjectId", "Name", "Slug", "Color", "Description", "IsDefault", "ArchivedAt", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), p."Id", 'Development', 'development', '#38bdf8', NULL, TRUE, NULL, now(), now()
                FROM "Projects" AS p
                ORDER BY p."CreatedAt", p."Id";
                """);

            migrationBuilder.Sql(
                """
                UPDATE "Agents" AS a
                SET "TeamId" = t."Id"
                FROM "Teams" AS t
                WHERE t."ProjectId" = a."ProjectId"
                  AND t."IsDefault"
                  AND a."TeamId" IS NULL;
                """);

            // Partial and expression indexes carry the real invariant: one shared role per name,
            // one team role per name inside a team, one default team per project and a
            // case-insensitive team name per project. They live in raw SQL because the EF model
            // cannot express the predicates, exactly like the M2 queue indexes.
            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX "ux_teams_project_name_key"
                    ON "Teams" ("ProjectId", lower(btrim("Name")));

                CREATE UNIQUE INDEX "ux_teams_project_default"
                    ON "Teams" ("ProjectId")
                    WHERE "IsDefault";

                CREATE UNIQUE INDEX "ux_roles_shared_name"
                    ON "Roles" (lower(btrim("Name")))
                    WHERE "TeamId" IS NULL;

                CREATE UNIQUE INDEX "ux_roles_team_name"
                    ON "Roles" ("TeamId", lower(btrim("Name")))
                    WHERE "TeamId" IS NOT NULL;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_Teams_TeamId_ProjectId",
                table: "Agents",
                columns: new[] { "TeamId", "ProjectId" },
                principalTable: "Teams",
                principalColumns: new[] { "Id", "ProjectId" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Roles_Teams_TeamId",
                table: "Roles",
                column: "TeamId",
                principalTable: "Teams",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The scoped role indexes must go before the scope column, and before any repair could
            // make two former team roles share a name.
            migrationBuilder.Sql(
                """
                DROP INDEX IF EXISTS "ux_roles_shared_name";
                DROP INDEX IF EXISTS "ux_roles_team_name";
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_Agents_Teams_TeamId_ProjectId",
                table: "Agents");

            migrationBuilder.DropForeignKey(
                name: "FK_Roles_Teams_TeamId",
                table: "Roles");

            migrationBuilder.DropTable(
                name: "Teams");

            migrationBuilder.DropIndex(
                name: "ix_roles_team_id",
                table: "Roles");

            migrationBuilder.DropIndex(
                name: "ix_agents_team_id",
                table: "Agents");

            migrationBuilder.DropIndex(
                name: "IX_Agents_TeamId_ProjectId",
                table: "Agents");

            migrationBuilder.DropColumn(
                name: "TeamId",
                table: "Roles");

            migrationBuilder.DropColumn(
                name: "TeamId",
                table: "Agents");

            migrationBuilder.Sql(
                """
                DO $$
                DECLARE duplicate_names text;
                BEGIN
                    SELECT string_agg(name, ', ' ORDER BY name) INTO duplicate_names
                    FROM (
                        SELECT lower(btrim("Name")) AS name
                        FROM "Roles"
                        GROUP BY 1
                        HAVING COUNT(*) > 1
                    ) AS duplicates;

                    IF duplicate_names IS NOT NULL THEN
                        RAISE EXCEPTION 'Cannot restore the global role name index: these role names collide after trimming and lower-casing: %. Rename or delete one role of each pair and retry.', duplicate_names;
                    END IF;
                END $$;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Roles_Name",
                table: "Roles",
                column: "Name",
                unique: true);
        }
    }
}
