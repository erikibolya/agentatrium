using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentAtrium.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDesignStudio : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BaseBranch",
                table: "TaskItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaseCommit",
                table: "TaskItems",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "TaskItems",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Implementation");

            migrationBuilder.AddColumn<Guid>(
                name: "SourceDesignStudyId",
                table: "TaskItems",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DesignStudies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Brief = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: false),
                    BriefApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    BriefApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Round = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    MaxRounds = table.Column<int>(type: "integer", nullable: false, defaultValue: 3),
                    VariantCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 3),
                    SelectedVariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    SelectedVariantHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApprovedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ImplementationTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    BranchName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BaseCommit = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BranchRetained = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    AdapterKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DesignStudies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DesignStudies_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DesignStudies_TaskItems_ImplementationTaskId",
                        column: x => x.ImplementationTaskId,
                        principalTable: "TaskItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_DesignStudies_TaskItems_TaskId",
                        column: x => x.TaskId,
                        principalTable: "TaskItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DesignVariants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StudyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    Index = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Rationale = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    ComponentPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    RenderPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CssPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DesignVariants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DesignVariants_DesignStudies_StudyId",
                        column: x => x.StudyId,
                        principalTable: "DesignStudies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DesignComments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StudyId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    AuthorAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuthorKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Body = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DesignComments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DesignComments_DesignStudies_StudyId",
                        column: x => x.StudyId,
                        principalTable: "DesignStudies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DesignComments_DesignVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "DesignVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "DesignDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StudyId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    Decision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ActorAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    Note = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    VariantHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DesignDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DesignDecisions_DesignStudies_StudyId",
                        column: x => x.StudyId,
                        principalTable: "DesignStudies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DesignDecisions_DesignVariants_VariantId",
                        column: x => x.VariantId,
                        principalTable: "DesignVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskItems_SourceDesignStudyId",
                table: "TaskItems",
                column: "SourceDesignStudyId");

            migrationBuilder.CreateIndex(
                name: "ix_design_comments_study_created",
                table: "DesignComments",
                columns: new[] { "StudyId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DesignComments_VariantId",
                table: "DesignComments",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "ix_design_decisions_study_created",
                table: "DesignDecisions",
                columns: new[] { "StudyId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DesignDecisions_VariantId",
                table: "DesignDecisions",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "ux_design_decisions_study_approve",
                table: "DesignDecisions",
                column: "StudyId",
                unique: true,
                filter: "\"Decision\" = 'Approve'");

            migrationBuilder.CreateIndex(
                name: "ix_design_studies_project_status",
                table: "DesignStudies",
                columns: new[] { "ProjectId", "Status" });

            migrationBuilder.CreateIndex(
                name: "ux_design_studies_implementation_task",
                table: "DesignStudies",
                column: "ImplementationTaskId",
                unique: true,
                filter: "\"ImplementationTaskId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_design_studies_task",
                table: "DesignStudies",
                column: "TaskId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_design_variants_study_round_index",
                table: "DesignVariants",
                columns: new[] { "StudyId", "Round", "Index" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_TaskItems_DesignStudies_SourceDesignStudyId",
                table: "TaskItems",
                column: "SourceDesignStudyId",
                principalTable: "DesignStudies",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TaskItems_DesignStudies_SourceDesignStudyId",
                table: "TaskItems");

            migrationBuilder.DropTable(
                name: "DesignComments");

            migrationBuilder.DropTable(
                name: "DesignDecisions");

            migrationBuilder.DropTable(
                name: "DesignVariants");

            migrationBuilder.DropTable(
                name: "DesignStudies");

            migrationBuilder.DropIndex(
                name: "IX_TaskItems_SourceDesignStudyId",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "BaseBranch",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "BaseCommit",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "TaskItems");

            migrationBuilder.DropColumn(
                name: "SourceDesignStudyId",
                table: "TaskItems");
        }
    }
}
