using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Knowledge;
using AgentAtrium.Core.Security;
using AgentAtrium.Core.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentAtrium.Infrastructure.Data;

public sealed class AtriumDbContext(DbContextOptions<AtriumDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<ProjectMembership> ProjectMemberships => Set<ProjectMembership>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<AgentInstance> Agents => Set<AgentInstance>();
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<ProjectLoop> ProjectLoops => Set<ProjectLoop>();
    public DbSet<ProjectSyncStateRecord> ProjectSyncStates => Set<ProjectSyncStateRecord>();
    public DbSet<ProjectSupervisorSchedule> ProjectSupervisorSchedules => Set<ProjectSupervisorSchedule>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunReviewCost> RunReviewCosts => Set<RunReviewCost>();
    public DbSet<ReviewAttempt> ReviewAttempts => Set<ReviewAttempt>();
    public DbSet<BudgetReservation> BudgetReservations => Set<BudgetReservation>();
    public DbSet<OpenCodeSessionOwner> OpenCodeSessionOwners => Set<OpenCodeSessionOwner>();
    public DbSet<RunEvent> RunEvents => Set<RunEvent>();
    public DbSet<RetryGuidanceAudit> RetryGuidanceAudits => Set<RetryGuidanceAudit>();
    public DbSet<Approval> Approvals => Set<Approval>();
    public DbSet<WorkerNode> Workers => Set<WorkerNode>();
    public DbSet<WorkerCommand> WorkerCommands => Set<WorkerCommand>();
    public DbSet<PlatformMaintenanceAction> PlatformMaintenanceActions => Set<PlatformMaintenanceAction>();
    public DbSet<MetricsSettings> MetricsSettings => Set<MetricsSettings>();
    public DbSet<AutonomySchedule> AutonomySchedules => Set<AutonomySchedule>();
    public DbSet<AutonomySession> AutonomySessions => Set<AutonomySession>();
    public DbSet<AutonomyProposal> AutonomyProposals => Set<AutonomyProposal>();
    public DbSet<AutonomyReport> AutonomyReports => Set<AutonomyReport>();
    public DbSet<AutonomyDecision> AutonomyDecisions => Set<AutonomyDecision>();
    public DbSet<MaintenanceDrain> MaintenanceDrains => Set<MaintenanceDrain>();
    public DbSet<SupervisorLease> SupervisorLeases => Set<SupervisorLease>();
    public DbSet<LanguageSetting> LanguageSettings => Set<LanguageSetting>();
    public DbSet<TemporaryBoost> TemporaryBoosts => Set<TemporaryBoost>();
    public DbSet<TemporaryBoostEvent> TemporaryBoostEvents => Set<TemporaryBoostEvent>();
    public DbSet<RemediationChat> RemediationChats => Set<RemediationChat>();
    public DbSet<RemediationChatMessage> RemediationChatMessages => Set<RemediationChatMessage>();
    public DbSet<TaskRecovery> TaskRecoveries => Set<TaskRecovery>();
    public DbSet<KnowledgeDocument> KnowledgeDocuments => Set<KnowledgeDocument>();
    public DbSet<KnowledgeCitation> KnowledgeCitations => Set<KnowledgeCitation>();
    public DbSet<KnowledgeEntry> KnowledgeEntries => Set<KnowledgeEntry>();
    public DbSet<KnowledgeEntryVersion> KnowledgeEntryVersions => Set<KnowledgeEntryVersion>();
    public DbSet<KnowledgeEntryAudit> KnowledgeEntryAudits => Set<KnowledgeEntryAudit>();
    public DbSet<DesignStudy> DesignStudies => Set<DesignStudy>();
    public DbSet<DesignVariant> DesignVariants => Set<DesignVariant>();
    public DbSet<DesignPreviewSession> DesignPreviewSessions => Set<DesignPreviewSession>();
    public DbSet<DesignComment> DesignComments => Set<DesignComment>();
    public DbSet<DesignDecision> DesignDecisions => Set<DesignDecision>();
    public DbSet<ProjectAudit> ProjectAudits => Set<ProjectAudit>();
    public DbSet<AuditFinding> AuditFindings => Set<AuditFinding>();

    private static readonly JsonSerializerOptions DependsOnJsonOptions = new(JsonSerializerDefaults.Web);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DisplayName).HasMaxLength(AccountValidation.MaxDisplayNameLength).IsRequired();
            entity.Property(x => x.Email).HasMaxLength(AccountValidation.MaxEmailLength).IsRequired();
            entity.Property(x => x.NormalizedEmail).HasMaxLength(AccountValidation.MaxEmailLength).IsRequired();
            entity.Property(x => x.PasswordHash).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.SecurityStamp).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Role).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.IsBootstrapAdmin).HasDefaultValue(false);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => x.NormalizedEmail).IsUnique();

            // The account itself is never deleted by administration; deactivation only revokes
            // sign-in and keeps every project, task and run row. The actor is recorded and the
            // account is set to null instead of cascading if that administrator is later removed.
            entity.HasOne(x => x.DeactivatedByAccount)
                .WithMany()
                .HasForeignKey(x => x.DeactivatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(x => x.RoleChangedByAccount)
                .WithMany()
                .HasForeignKey(x => x.RoleChangedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ProjectMembership>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CanReview).HasDefaultValue(false);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // One membership per account/project. The unique key is the authority against a
            // duplicate share request or a racing admin action.
            entity.HasIndex(x => new { x.ProjectId, x.AccountId })
                .IsUnique()
                .HasDatabaseName("ux_project_memberships_project_account");
            entity.HasIndex(x => x.AccountId)
                .HasDatabaseName("ix_project_memberships_account");

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Memberships)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Account)
                .WithMany(x => x.ProjectMemberships)
                .HasForeignKey(x => x.AccountId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.CreatedByAccount)
                .WithMany()
                .HasForeignKey(x => x.CreatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(x => x.UpdatedByAccount)
                .WithMany()
                .HasForeignKey(x => x.UpdatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(160).IsRequired();
            entity.Property(x => x.RepoPath).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.DefaultBranch).HasMaxLength(120).IsRequired();
            entity.Property(x => x.SetupCommand).HasMaxLength(2048);
            entity.Property(x => x.VerifyCommand).HasMaxLength(2048);
            entity.Property(x => x.WorktreeRoot).HasMaxLength(1024);
            entity.Property(x => x.BudgetUsd).HasPrecision(18, 2);
            entity.Property(x => x.DailyBudgetUsd).HasPrecision(18, 2);
            entity.Property(x => x.ReviewMode).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ReviewerRoleName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.AutoRecoveryEnabled).HasDefaultValue(true).IsRequired();
            entity.Property(x => x.RecoveryDailyCap).HasDefaultValue(2).IsRequired();
            entity.Property(x => x.PublishPolicy)
                .HasConversion<string>()
                .HasMaxLength(16)
                .HasDefaultValue(PublishPolicy.Stable)
                .IsRequired();
            entity.Property(x => x.PublishBatchMinCommits)
                .HasDefaultValue(PublishPolicyRules.DefaultBatchMinCommits)
                .IsRequired();
            entity.Property(x => x.PublishBatchMaxAgeMinutes)
                .HasDefaultValue(PublishPolicyRules.DefaultBatchMaxAgeMinutes)
                .IsRequired();
            entity.HasIndex(x => x.Name).IsUnique();
            entity.HasIndex(x => x.DefaultWorkerId);

            entity.HasOne(x => x.DefaultWorker)
                .WithMany()
                .HasForeignKey(x => x.DefaultWorkerId)
                .OnDelete(DeleteBehavior.SetNull);

            // The active-project queries (directory, board default, supervisor selector) all
            // filter on this column; a partial index keeps the common active path cheap.
            entity.HasIndex(x => x.ArchivedAt)
                .HasDatabaseName("ix_projects_archived_at")
                .HasFilter("\"ArchivedAt\" IS NULL");

            entity.HasIndex(x => x.OwnerAccountId);
            entity.HasOne(x => x.OwnerAccount)
                .WithMany()
                .HasForeignKey(x => x.OwnerAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "ck_projects_publish_batch_min_commits",
                    $"\"PublishBatchMinCommits\" BETWEEN {PublishPolicyRules.MinBatchMinCommits} AND {PublishPolicyRules.MaxBatchMinCommits}");
                table.HasCheckConstraint(
                    "ck_projects_publish_batch_max_age",
                    $"\"PublishBatchMaxAgeMinutes\" BETWEEN {PublishPolicyRules.MinBatchMaxAgeMinutes} AND {PublishPolicyRules.MaxBatchMaxAgeMinutes}");
            });
        });

        modelBuilder.Entity<ProjectSyncStateRecord>(entity =>
        {
            entity.HasKey(x => x.ProjectId);
            entity.Property(x => x.Message).IsRequired();
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.CheckoutState).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.CheckoutDefaultBranch).HasMaxLength(120);
            entity.Property(x => x.CheckoutCurrentBranch).HasMaxLength(120);
            entity.Property(x => x.CheckoutHeadSha).HasMaxLength(64);
            entity.Property(x => x.CheckoutUpstreamRef).HasMaxLength(200);
            entity.Property(x => x.CheckoutUpstreamSha).HasMaxLength(64);
            entity.Property(x => x.Branch).HasMaxLength(200);
            entity.Property(x => x.CommitSha).HasMaxLength(64);
            entity.Property(x => x.PullRequestUrl).HasMaxLength(500);
            entity.Property(x => x.Error).HasMaxLength(2000);
            entity.Property(x => x.PublishPolicy).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.WaitingReason).HasMaxLength(2000);
            entity.Property(x => x.LastTrigger).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ManualPublishRequestedBy).HasMaxLength(200);
            entity.Property(x => x.OccurredAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            var stringList = new ValueConverter<List<string>, string>(
                values => JsonSerializer.Serialize(values, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<string>>(json, DependsOnJsonOptions) ?? new List<string>());
            var stringListComparer = new ValueComparer<List<string>>(
                (left, right) => left != null && right != null && left.SequenceEqual(right),
                values => values.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
                values => values.ToList());
            entity.Property(x => x.SupersededBranches)
                .HasColumnType("jsonb")
                .HasConversion(stringList, stringListComparer)
                .HasDefaultValueSql("'[]'::jsonb")
                .IsRequired();
            entity.Property(x => x.BackupBranches)
                .HasColumnType("jsonb")
                .HasConversion(stringList, stringListComparer)
                .HasDefaultValueSql("'[]'::jsonb")
                .IsRequired();
            entity.Property(x => x.SupersededPullRequests)
                .HasColumnType("jsonb")
                .HasConversion(stringList, stringListComparer)
                .HasDefaultValueSql("'[]'::jsonb")
                .IsRequired();

            entity.HasOne(x => x.Project)
                .WithOne()
                .HasForeignKey<ProjectSyncStateRecord>(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Role>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.AgentName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.SystemPrompt).IsRequired();
            entity.Property(x => x.PermissionsJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.TeamId).HasDatabaseName("ix_roles_team_id");

            // Name uniqueness is scope-dependent and partial, so it is created by raw SQL in the
            // AddProjectTeams migration (ux_roles_shared_name, ux_roles_team_name) instead of the
            // EF model. The old global IX_Roles_Name is dropped by that migration.
            entity.HasOne(x => x.Team)
                .WithMany(team => team.Roles)
                .HasForeignKey(x => x.TeamId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Team>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(Team.MaxNameLength).IsRequired();
            entity.Property(x => x.Slug).HasMaxLength(Team.MaxSlugLength).IsRequired();
            entity.Property(x => x.Color).HasMaxLength(7).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(Team.MaxDescriptionLength);
            entity.Property(x => x.IsDefault).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // The alternate key lets the agent foreign key prove that an agent and its team are in
            // the same project instead of trusting two independent columns.
            entity.HasAlternateKey(x => new { x.Id, x.ProjectId })
                .HasName("ux_teams_id_project");

            entity.HasIndex(x => new { x.ProjectId, x.Slug })
                .IsUnique()
                .HasDatabaseName("ux_teams_project_slug");

            entity.HasIndex(x => x.ProjectId)
                .HasDatabaseName("ix_teams_project_active")
                .HasFilter("\"ArchivedAt\" IS NULL");

            // The case-insensitive name uniqueness and the one-default-team rule are partial
            // indexes created by raw SQL in AddProjectTeams; PostgreSQL needs the predicates.
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_teams_color", "\"Color\" ~ '^#[0-9a-f]{6}$'");
                table.HasCheckConstraint("ck_teams_slug", "\"Slug\" ~ '^[a-z0-9]+(-[a-z0-9]+)*$'");
                table.HasCheckConstraint("ck_teams_name", "\"Name\" <> ''");
            });

            entity.HasOne(x => x.Project)
                .WithMany(project => project.Teams)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentInstance>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Initials).HasMaxLength(8).IsRequired();
            entity.Property(x => x.Color).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Avatar).HasMaxLength(32).IsRequired().HasDefaultValue(AgentAvatars.Default.Id);
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.CurrentTask).HasMaxLength(500);
            entity.Property(x => x.CostToday).HasPrecision(18, 4);
            entity.HasIndex(x => new { x.ProjectId, x.DeskIndex }).IsUnique();
            entity.HasIndex(x => x.RoleId);
            entity.HasIndex(x => x.TeamId).HasDatabaseName("ix_agents_team_id");
            entity.HasIndex(x => x.WorkerId);
            entity.HasIndex(x => x.TemporaryBoostId);

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Role)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.Team)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => new { x.TeamId, x.ProjectId })
                .HasPrincipalKey(x => new { x.Id, x.ProjectId })
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.Worker)
                .WithMany()
                .HasForeignKey(x => x.WorkerId)
                .OnDelete(DeleteBehavior.SetNull);

            // A temporary externalist points at the boost that created it. Deleting the boost is not
            // part of the product flow, but SetNull keeps a hand-repaired row from cascading into an
            // agent that may still own run history.
            entity.HasOne(x => x.TemporaryBoost)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => x.TemporaryBoostId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TaskItem>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.AcceptanceCriteria).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Kind)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired()
                .HasDefaultValue(TaskKind.Implementation);
            entity.Property(x => x.BaseBranch).HasMaxLength(200);
            entity.Property(x => x.BaseCommit).HasMaxLength(64);
            entity.Property(x => x.Priority).HasDefaultValue(3);
            entity.Property(x => x.AvailableAt).IsRequired().HasDefaultValueSql("now()");
            entity.Property(x => x.LeaseOwner).HasMaxLength(200);
            entity.Property(x => x.ClaimedAgentId);
            entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(64);
            entity.Property(x => x.RetryGuidance).HasMaxLength(2000);
            entity.Property(x => x.RetryGuidanceActor).HasMaxLength(200);
            entity.Property(x => x.BudgetUsd).HasPrecision(18, 2);
            entity.Property(x => x.WorkScope).HasMaxLength(120);
            entity.HasIndex(x => x.ClaimedAgentId);

            // The review-decision claim is read and written by the primary-key UPDATE only, but
            // the expiry index keeps a future reaper and manual cleanup cheap.
            entity.HasIndex(x => x.DecisionClaimUntil)
                .HasDatabaseName("ix_tasks_decision_claim_until")
                .HasFilter("\"DecisionClaimUntil\" IS NOT NULL");

            // The dependency list is a jsonb array of task ids. The comparer lets EF notice an
            // in-place list mutation; without it a changed list would not be persisted.
            var dependsOnTaskIds = new ValueConverter<List<Guid>, string>(
                ids => JsonSerializer.Serialize(ids, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<Guid>>(json, DependsOnJsonOptions) ?? new List<Guid>());
            var dependsOnTaskIdsComparer = new ValueComparer<List<Guid>>(
                (left, right) => left!.SequenceEqual(right!),
                ids => ids.Aggregate(0, (hash, id) => HashCode.Combine(hash, id)),
                ids => ids.ToList());

            entity.Property(x => x.DependsOnTaskIds)
                .HasColumnType("jsonb")
                .HasConversion(dependsOnTaskIds, dependsOnTaskIdsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            entity.HasIndex(x => new { x.ProjectId, x.Status, x.Priority });

            // The metrics page filters tasks by project and by their created/completed time. The
            // completed index is partial because most rows are not finished yet.
            entity.HasIndex(x => new { x.ProjectId, x.CreatedAt })
                .HasDatabaseName("ix_tasks_project_created");
            entity.HasIndex(x => new { x.ProjectId, x.CompletedAt })
                .HasDatabaseName("ix_tasks_project_completed")
                .HasFilter("\"CompletedAt\" IS NOT NULL");

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Tasks)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.ParentTask)
                .WithMany()
                .HasForeignKey(x => x.ParentTaskId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => x.ParentTaskId);

            entity.HasOne(x => x.Role)
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(x => x.OwnerAccountId);
            entity.HasOne(x => x.OwnerAccount)
                .WithMany()
                .HasForeignKey(x => x.OwnerAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            // The creator is audit evidence for a human-submitted task. It is deliberately
            // separate from ownership so a later reassignment cannot rewrite who submitted it.
            entity.HasIndex(x => x.CreatedByAccountId);
            entity.HasOne(x => x.CreatedByAccount)
                .WithMany()
                .HasForeignKey(x => x.CreatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(x => x.AutonomySessionId);
            entity.HasIndex(x => x.AutonomyProposalId);

            entity.HasOne(x => x.AutonomySession)
                .WithMany(x => x.Tasks)
                .HasForeignKey(x => x.AutonomySessionId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(x => x.AutonomyProposal)
                .WithMany(x => x.Tasks)
                .HasForeignKey(x => x.AutonomyProposalId)
                .OnDelete(DeleteBehavior.SetNull);

            // The one-to-one design link is owned by DesignStudy: TaskId is unique and cascades
            // with the design task, while the implementation task's SourceDesignStudyId keeps the
            // audit link if a study row is ever removed.
            entity.HasOne(x => x.SourceDesignStudy)
                .WithMany(study => study.SourceTasks)
                .HasForeignKey(x => x.SourceDesignStudyId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => x.SourceDesignStudyId);
        });

        modelBuilder.Entity<TemporaryBoost>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Mode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Warning).HasMaxLength(2048);
            entity.Property(x => x.CreatedBy).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.ProjectId, x.Status });
            entity.HasIndex(x => new { x.Status, x.ExpiresAt });
            entity.HasIndex(x => x.TeamId).HasDatabaseName("ix_boosts_team_id");

            entity.HasOne(x => x.Project)
                .WithMany(x => x.TemporaryBoosts)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            // The composite key proves the boost and its team are in the same project; it is the
            // same alternate-key pattern the agent binding uses.
            entity.HasOne(x => x.Team)
                .WithMany(team => team.TemporaryBoosts)
                .HasForeignKey(x => new { x.TeamId, x.ProjectId })
                .HasPrincipalKey(x => new { x.Id, x.ProjectId })
                .OnDelete(DeleteBehavior.Restrict);

            var roleMix = new ValueConverter<List<TemporaryBoostRoleAllocation>, string>(
                allocations => JsonSerializer.Serialize(allocations, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<TemporaryBoostRoleAllocation>>(json, DependsOnJsonOptions)
                    ?? new List<TemporaryBoostRoleAllocation>());
            var roleMixComparer = new ValueComparer<List<TemporaryBoostRoleAllocation>>(
                (left, right) => left!.SequenceEqual(right!),
                allocations => allocations.Aggregate(
                    0,
                    (hash, allocation) => HashCode.Combine(
                        hash,
                        allocation.RoleId,
                        allocation.RoleName,
                        allocation.Agents)),
                allocations => allocations.ToList());

            entity.Property(x => x.Roles)
                .HasColumnType("jsonb")
                .HasConversion(roleMix, roleMixComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            var taskSet = new ValueConverter<List<Guid>, string>(
                ids => JsonSerializer.Serialize(ids, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<Guid>>(json, DependsOnJsonOptions) ?? new List<Guid>());
            var taskSetComparer = new ValueComparer<List<Guid>>(
                (left, right) => left!.SequenceEqual(right!),
                ids => ids.Aggregate(0, (hash, id) => HashCode.Combine(hash, id)),
                ids => ids.ToList());

            entity.Property(x => x.TaskSetTaskIds)
                .HasColumnType("jsonb")
                .HasConversion(taskSet, taskSetComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
        });

        modelBuilder.Entity<TemporaryBoostEvent>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Type).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Actor).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Detail).HasMaxLength(2048);
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(x => new { x.BoostId, x.CreatedAt });

            entity.HasOne(x => x.Boost)
                .WithMany(x => x.Events)
                .HasForeignKey(x => x.BoostId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkerNode>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.MachineName).HasMaxLength(200);
            entity.Property(x => x.OperatingSystem).HasMaxLength(100);
            entity.Property(x => x.AppVersion).HasMaxLength(40);
            entity.Property(x => x.BuildCommit).HasMaxLength(64);
            entity.Property(x => x.HeartbeatSeconds);
            entity.Property(x => x.RepositoriesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.CapabilitiesJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.PathMappingsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.HardwareProfileJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.Name).IsUnique();
            entity.HasIndex(x => x.TokenHash).IsUnique();
        });

        modelBuilder.Entity<WorkerCommand>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(80).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ResultJson).HasColumnType("jsonb");
            entity.Property(x => x.Error).HasMaxLength(4000);
            entity.Property(x => x.FailureReason).HasConversion<string>().HasMaxLength(64);
            entity.HasIndex(x => new { x.WorkerId, x.Status, x.CreatedAt });
            entity.HasIndex(x => new { x.Status, x.ExpiresAt });

            // A worker can have at most one live self-update. The request path checks first, but two
            // concurrent requests can both pass that check; this partial unique index is the real
            // guard against queueing two restart commands.
            entity.HasIndex(x => x.WorkerId)
                .IsUnique()
                .HasFilter("\"Kind\" = 'worker.update' AND \"Status\" IN ('Pending', 'Running')")
                .HasDatabaseName("IX_WorkerCommands_WorkerId_ActiveUpdate");

            entity.HasOne(x => x.Worker)
                .WithMany()
                .HasForeignKey(x => x.WorkerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlatformMaintenanceAction>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Reason).HasMaxLength(64);
            entity.Property(x => x.Detail).HasMaxLength(2000);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(200).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => x.IdempotencyKey).IsUnique();
            entity.HasIndex(x => new { x.ProjectId, x.CreatedAt });
            entity.HasIndex(x => new { x.WorkerId, x.CreatedAt });
        });

        modelBuilder.Entity<ProjectLoop>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(64);
            entity.Property(x => x.StopDetail).HasMaxLength(1000);
            entity.Property(x => x.UpdatedAt).IsRequired();
            entity.Property(x => x.UpdatedBy).HasMaxLength(32).IsRequired();
            entity.HasIndex(x => x.ProjectId).IsUnique();

            entity.HasOne(x => x.Project)
                .WithOne(x => x.Loop)
                .HasForeignKey<ProjectLoop>(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectSupervisorSchedule>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Enabled).HasDefaultValue(false);
            entity.Property(x => x.TimeZoneId)
                .HasMaxLength(SupervisorScheduleLimits.MaxTimeZoneIdLength)
                .HasDefaultValue(SupervisorScheduleLimits.DefaultTimeZoneId)
                .IsRequired();
            entity.Property(x => x.FinishInProgress).HasDefaultValue(true);
            entity.Property(x => x.UpdatedBy).HasMaxLength(200).IsRequired();
            entity.HasIndex(x => x.ProjectId)
                .IsUnique()
                .HasDatabaseName("ux_project_supervisor_schedules_project");

            // Overlapping windows are allowed and merged by the calculator. The comparer is
            // structural so an in-place list edit is noticed by EF.
            var windows = new ValueConverter<List<SupervisorWorkingWindow>, string>(
                value => JsonSerializer.Serialize(value, SupervisorScheduleJson.Options),
                json => JsonSerializer.Deserialize<List<SupervisorWorkingWindow>>(
                    json,
                    SupervisorScheduleJson.Options) ?? new List<SupervisorWorkingWindow>());
            var windowsComparer = new ValueComparer<List<SupervisorWorkingWindow>>(
                (left, right) => left != null && right != null && left.SequenceEqual(right),
                value => value.Aggregate(
                    0,
                    (hash, window) => HashCode.Combine(
                        hash,
                        window.Days,
                        window.Start,
                        window.End)),
                value => value.ToList());

            entity.Property(x => x.Windows)
                .HasColumnName("WindowsJson")
                .HasColumnType("jsonb")
                .HasConversion(windows, windowsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Run>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OpenCodeSessionId).HasMaxLength(200);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Attempt).HasDefaultValue(1);
            entity.Property(x => x.WorktreePath).HasMaxLength(1024);
            entity.Property(x => x.BranchName).HasMaxLength(255);
            entity.Property(x => x.CommitSha).HasMaxLength(64);
            entity.Property(x => x.UsageJson).HasColumnType("jsonb");
            entity.Property(x => x.DiffStat).HasMaxLength(4000);
            entity.Property(x => x.VerifyCommand).HasMaxLength(2048);
            entity.Property(x => x.FailureReason).HasMaxLength(120);
            entity.Property(x => x.CostUsd).HasPrecision(18, 4);
            entity.Property(x => x.ReviewCostUsd).HasPrecision(18, 4);
            entity.Property(x => x.Summary);
            entity.Property(x => x.KnowledgeCitationsRecorded).HasDefaultValue(false);
            entity.HasIndex(x => new { x.TaskId, x.StartedAt });
            entity.HasIndex(x => x.OpenCodeSessionId);
            entity.HasIndex(x => x.WorkerId);

            // Utilization and cost trends read runs by their start/end window.
            entity.HasIndex(x => new { x.StartedAt, x.EndedAt })
                .HasDatabaseName("ix_runs_started_ended");

            entity.HasOne(x => x.Task)
                .WithMany(x => x.Runs)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Agent)
                .WithMany(x => x.Runs)
                .HasForeignKey(x => x.AgentInstanceId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.Worker)
                .WithMany()
                .HasForeignKey(x => x.WorkerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<OpenCodeSessionOwner>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SessionId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.HasIndex(x => x.SessionId).IsUnique();
            entity.HasIndex(x => x.WorkerId);

            entity.HasOne(x => x.Worker)
                .WithMany()
                .HasForeignKey(x => x.WorkerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RunReviewCost>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SessionId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.CostUsd).HasPrecision(18, 4);
            entity.Property(x => x.CreatedAt).IsRequired();

            // One ledger row per reviewer session: a repeated write for the same session cannot add
            // its cost twice, while a retried reviewer gets a new session row and accumulates.
            entity.HasIndex(x => new { x.RunId, x.SessionId })
                .IsUnique()
                .HasDatabaseName("ux_run_review_costs_run_session");

            entity.HasOne(x => x.Run)
                .WithMany(x => x.ReviewCosts)
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReviewAttempt>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OpenCodeSessionId).HasMaxLength(200);
            entity.Property(x => x.Directory).HasMaxLength(1024);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.LeaseOwner).HasMaxLength(100).IsRequired();
            entity.Property(x => x.LeaseExpiresAt).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // The durable fence behind the reviewer lane: wherever two app processes or two ticks
            // race, only one of them can hold an active reviewer attempt for a run. The winner is
            // the only process allowed to create a session; everyone else gets a conflict.
            entity.HasIndex(x => x.RunId)
                .IsUnique()
                .HasFilter("\"Status\" IN ('Pending', 'Prompted')")
                .HasDatabaseName("ux_review_attempts_active_run");
            entity.HasIndex(x => new { x.RunId, x.Attempt })
                .IsUnique()
                .HasDatabaseName("ux_review_attempts_run_attempt");
            entity.HasIndex(x => new { x.Status, x.LeaseExpiresAt })
                .HasDatabaseName("ix_review_attempts_status_lease");

            entity.HasOne(x => x.Run)
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Worker)
                .WithMany()
                .HasForeignKey(x => x.WorkerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<BudgetReservation>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.LeaseOwner).HasMaxLength(200);
            entity.Property(x => x.AmountUsd).HasPrecision(18, 4);
            entity.Property(x => x.StartedAt).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();

            // One reservation per exact claim. Concurrent inserts for the same task/attempt cannot
            // both win; an unbound row has a null key and PostgreSQL keeps those distinct.
            entity.HasIndex(x => new { x.TaskId, x.Attempt })
                .IsUnique()
                .HasDatabaseName("ux_budget_reservations_task_attempt");
            entity.HasIndex(x => new { x.ProjectId, x.StartedAt })
                .HasDatabaseName("ix_budget_reservations_project_started");

            // Only the project is a hard foreign key. TaskId is the claim snapshot; a task deleted
            // while its reservation is settling must not turn recovery cleanup into a FK failure.
            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RunEvent>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Type).HasMaxLength(120).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.RunId, x.CreatedAt });

            entity.HasOne(x => x.Run)
                .WithMany(x => x.Events)
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RetryGuidanceAudit>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Actor).HasMaxLength(200).IsRequired();
            entity.Property(x => x.PreviousGuidance).HasMaxLength(2000);
            entity.Property(x => x.PreviousGuidanceActor).HasMaxLength(200);
            entity.Property(x => x.Guidance).HasMaxLength(2000);
            entity.Property(x => x.GuidanceActor).HasMaxLength(200);
            entity.HasIndex(x => new { x.TaskId, x.CreatedAt });
            entity.HasIndex(x => x.RunId);

            entity.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            // Deleting one run must not erase the retry audit; the task-level history remains.
            entity.HasOne(x => x.Run)
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Approval>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(80).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => new { x.RunId, x.Status });
            entity.HasIndex(x => new { x.Kind, x.CreatedAt })
                .HasDatabaseName("ix_approvals_kind_created");

            // One durable final decision per run. This is the last fence behind the decision
            // claim: even a path that bypassed the claim cannot record two verdicts for one run.
            entity.HasIndex(x => x.RunId)
                .IsUnique()
                .HasFilter("\"Kind\" = 'review.decision'")
                .HasDatabaseName("ux_approvals_review_decision_run");

            entity.HasOne(x => x.Run)
                .WithMany(x => x.Approvals)
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RemediationChat>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.OpenCodeSessionId).HasMaxLength(200);
            entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.Property(x => x.LastError).HasMaxLength(1000);
            entity.Property(x => x.CreatedBy).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // One open conversation per task. A closed conversation stays as history; opening a
            // new one first closes the previous row, so a task never has two competing chats.
            entity.HasIndex(x => x.TaskId)
                .IsUnique()
                .HasFilter("\"Status\" <> 'Closed'")
                .HasDatabaseName("ux_remediation_chats_task_open");
            entity.HasIndex(x => new { x.ProjectId, x.TaskId, x.CreatedAt });

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Run)
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RemediationChatMessage>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Author).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Content).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.ChatId, x.CreatedAt });
            entity.HasIndex(x => new { x.ProjectId, x.TaskId, x.CreatedAt });

            entity.HasOne(x => x.Chat)
                .WithMany(x => x.Messages)
                .HasForeignKey(x => x.ChatId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TaskRecovery>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Action).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(64);
            entity.Property(x => x.FailureSignature).HasMaxLength(600).IsRequired();
            entity.Property(x => x.StopDetail).HasMaxLength(4000);
            // Text, not jsonb: an invalid plan must still be stored as audit evidence before the
            // recovery escalates.
            entity.Property(x => x.PlanJson).HasColumnType("text");
            entity.Property(x => x.Guidance).HasMaxLength(1000);
            entity.Property(x => x.Summary).HasMaxLength(4000);
            entity.Property(x => x.Attempt).HasDefaultValue(1);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            var remediationTaskIds = new ValueConverter<List<Guid>, string>(
                ids => JsonSerializer.Serialize(ids, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<Guid>>(json, DependsOnJsonOptions) ?? new List<Guid>());
            var remediationTaskIdsComparer = new ValueComparer<List<Guid>>(
                (left, right) => left!.SequenceEqual(right!),
                ids => ids.Aggregate(0, (hash, id) => HashCode.Combine(hash, id)),
                ids => ids.ToList());

            entity.Property(x => x.RemediationTaskIds)
                .HasColumnType("jsonb")
                .HasConversion(remediationTaskIds, remediationTaskIdsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            // The fence: one automatic recovery per task and failure signature. A new run or a new
            // commit is a new signature and may be recovered again.
            entity.HasIndex(x => new { x.TaskId, x.FailureSignature })
                .IsUnique()
                .HasDatabaseName("ux_task_recoveries_task_signature");

            entity.HasIndex(x => new { x.ProjectId, x.Status, x.CreatedAt })
                .HasDatabaseName("ix_task_recoveries_project_status_created");
            entity.HasIndex(x => new { x.TaskId, x.CreatedAt })
                .HasDatabaseName("ix_task_recoveries_task_created");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Task)
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MetricsSettings>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.MinCompletedTasks).IsRequired();
            entity.Property(x => x.LookbackDays).IsRequired();
            entity.Property(x => x.SustainedWindowDays).IsRequired();
            entity.Property(x => x.UtilizationThresholdPercent).IsRequired();
            entity.Property(x => x.QueueWaitThresholdMinutes).IsRequired();
            entity.Property(x => x.ExtraAgents).IsRequired();
            entity.Property(x => x.AgentCostPerPeriodUsd).HasPrecision(18, 2).IsRequired();
            entity.Property(x => x.ValuePerCompletedTaskUsd).HasPrecision(18, 2).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
            entity.Property(x => x.UpdatedBy).HasMaxLength(32).IsRequired();
        });

        modelBuilder.Entity<AutonomySchedule>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Objective).IsRequired();
            entity.Property(x => x.Recurrence).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.TimeZoneId).HasMaxLength(100).IsRequired();
            entity.Property(x => x.StartAt).IsRequired();
            entity.Property(x => x.DurationMinutes).HasDefaultValue(60);
            entity.Property(x => x.MaxProposals).HasDefaultValue(1);
            entity.Property(x => x.BudgetCapUsd).HasPrecision(18, 2).HasDefaultValue(25m);
            entity.Property(x => x.Enabled).HasDefaultValue(true);
            entity.Property(x => x.CreatedAt).IsRequired();

            // A project cannot have two schedules with the same operator-facing name. Schedules
            // are never silently merged, so a duplicate is a conflict the caller must resolve.
            entity.HasIndex(x => new { x.ProjectId, x.Name }).IsUnique();

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AutonomySession>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OccurrenceKey).HasMaxLength(120).IsRequired();
            entity.Property(x => x.ScheduledFor).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Objective).IsRequired();
            entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(64);
            entity.Property(x => x.MaxProposals).HasDefaultValue(1);
            entity.Property(x => x.BudgetCapUsd).HasPrecision(18, 2).HasDefaultValue(25m);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.Summary).HasMaxLength(4000);
            entity.Property(x => x.Error).HasMaxLength(4000);

            // One session per schedule occurrence. PostgreSQL treats null ScheduleId rows as
            // distinct, so manually started sessions are not constrained by this index.
            entity.HasIndex(x => new { x.ScheduleId, x.OccurrenceKey })
                .IsUnique()
                .HasDatabaseName("ux_autonomy_sessions_schedule_occurrence");

            // The scheduler scans due sessions per project; the status and time make that cheap.
            entity.HasIndex(x => new { x.ProjectId, x.Status, x.ScheduledFor })
                .HasDatabaseName("ix_autonomy_sessions_project_status_scheduled");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Schedule)
                .WithMany(x => x.Sessions)
                .HasForeignKey(x => x.ScheduleId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AutonomyProposal>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Ordinal).HasDefaultValue(1);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Summary).IsRequired();
            entity.Property(x => x.Rationale).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();

            // The ordinal makes a retried submit idempotent: the same session cannot insert the
            // same ordinal twice, while MaxProposals still bounds how many ordinals it may use.
            entity.HasIndex(x => new { x.SessionId, x.Ordinal })
                .IsUnique()
                .HasDatabaseName("ux_autonomy_proposals_session_ordinal");

            entity.HasIndex(x => new { x.Status, x.CreatedAt })
                .HasDatabaseName("ix_autonomy_proposals_status_created");

            entity.HasOne(x => x.Session)
                .WithMany(x => x.Proposals)
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AutonomyReport>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Body).IsRequired();
            entity.Property(x => x.SchemaVersion).HasMaxLength(40).IsRequired();
            entity.Property(x => x.Version).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Trigger).HasMaxLength(32).IsRequired();
            entity.Property(x => x.GeneratedAt).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.SessionId, x.CreatedAt });

            // One row per session version. A retried or racing generation can never overwrite an
            // existing version; the service retries with the next version or reports a conflict.
            entity.HasIndex(x => new { x.SessionId, x.Version })
                .IsUnique()
                .HasDatabaseName("ux_autonomy_reports_session_version");

            entity.HasOne(x => x.Session)
                .WithMany(x => x.Reports)
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AutonomyDecision>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Actor).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Rationale).HasMaxLength(4000);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.SessionId, x.CreatedAt });

            // A proposal is decided at most once. A null proposal id (a session-level decision)
            // is exempt from the unique index.
            entity.HasIndex(x => x.ProposalId)
                .IsUnique()
                .HasFilter("\"ProposalId\" IS NOT NULL")
                .HasDatabaseName("ux_autonomy_decisions_proposal");

            entity.HasOne(x => x.Session)
                .WithMany(x => x.Decisions)
                .HasForeignKey(x => x.SessionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Proposal)
                .WithMany(x => x.Decisions)
                .HasForeignKey(x => x.ProposalId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<LanguageSetting>(entity =>
        {
            entity.HasKey(x => x.Id);

            // The row is a singleton, so the identity column is never generated and the seeded id
            // stays 1. The language is a short stable code (en/cs), not a display name.
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Language).HasMaxLength(8).IsRequired().HasDefaultValue(AtriumLanguages.Default);
            entity.Property(x => x.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<MaintenanceDrain>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Actor).HasMaxLength(64).IsRequired();
            entity.Property(x => x.InstanceId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.StartedAt).IsRequired();
            entity.Property(x => x.DeadlineAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
            entity.Property(x => x.Message).HasMaxLength(2000);
            entity.Property(x => x.ResumedBy).HasMaxLength(64);

            // The status endpoint and the startup check read the newest row; this index keeps
            // both cheap as drain history grows.
            entity.HasIndex(x => new { x.StartedAt, x.Id })
                .HasDatabaseName("ix_maintenance_drains_started");

            var pausedProjectIds = new ValueConverter<List<Guid>, string>(
                ids => JsonSerializer.Serialize(ids, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<Guid>>(json, DependsOnJsonOptions) ?? new List<Guid>());
            var pausedProjectIdsComparer = new ValueComparer<List<Guid>>(
                (left, right) => left!.SequenceEqual(right!),
                ids => ids.Aggregate(0, (hash, id) => HashCode.Combine(hash, id)),
                ids => ids.ToList());

            entity.Property(x => x.PausedProjectIds)
                .HasColumnType("jsonb")
                .HasConversion(pausedProjectIds, pausedProjectIdsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");
        });

        modelBuilder.Entity<SupervisorLease>(entity =>
        {
            entity.HasKey(x => x.Id);

            // A singleton row: the id is never generated, and the database rejects a second row.
            // The conditional acquire/renew updates address exactly this key, so two app processes
            // cannot both believe they own the supervisor.
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.ToTable(table => table.HasCheckConstraint(
                "ck_supervisor_leases_singleton",
                $"\"Id\" = {SupervisorLease.SingletonId}"));
            entity.Property(x => x.OwnerId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.WorkerId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.LeaseExpiresAt).IsRequired();
            entity.Property(x => x.AcquiredAt).IsRequired();
            entity.Property(x => x.RenewedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // The heartbeat/status paths read the singleton by key. The expiry index keeps a future
            // lease takeover or diagnostic query cheap without a table scan.
            entity.HasIndex(x => x.LeaseExpiresAt)
                .HasDatabaseName("ix_supervisor_leases_expires");
        });

        modelBuilder.Entity<KnowledgeDocument>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Key).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Body).IsRequired();
            entity.Property(x => x.CreatedBy).HasMaxLength(120).IsRequired();
            entity.Property(x => x.ApprovedBy).HasMaxLength(120);
            entity.Property(x => x.RejectionReason).HasMaxLength(2000);
            entity.Property(x => x.EmbeddingStatus).HasMaxLength(32).IsRequired();
            entity.Property(x => x.EmbeddingContentHash).HasMaxLength(64);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();
            entity.Property(x => x.Pinned).HasDefaultValue(false);

            var documentTagsConverter = new ValueConverter<List<string>, string>(
                tags => JsonSerializer.Serialize(tags, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<string>>(json, DependsOnJsonOptions) ?? new List<string>());
            var documentTagsComparer = new ValueComparer<List<string>>(
                (left, right) => left!.SequenceEqual(right!, StringComparer.Ordinal),
                tags => tags.Aggregate(0, (hash, tag) => HashCode.Combine(hash, tag)),
                tags => tags.ToList());

            entity.Property(x => x.Tags)
                .HasColumnType("jsonb")
                .HasConversion(documentTagsConverter, documentTagsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            entity.HasIndex(x => new { x.ProjectId, x.Scope, x.RoleId, x.Key })
                .HasDatabaseName("ix_knowledge_documents_scope_key");
            entity.HasIndex(x => new { x.ProjectId, x.Status, x.UpdatedAt })
                .HasDatabaseName("ix_knowledge_documents_project_status");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Role)
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.SetNull);

            // Both self references are optional history links. They must be configured explicitly
            // or EF would infer one navigation as the inverse of the other.
            entity.HasOne(x => x.Supersedes)
                .WithMany()
                .HasForeignKey(x => x.SupersedesDocumentId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(x => x.SupersededBy)
                .WithMany()
                .HasForeignKey(x => x.SupersededByDocumentId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<KnowledgeCitation>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Excerpt).IsRequired();
            entity.Property(x => x.Marker).HasMaxLength(32).IsRequired().HasDefaultValue(string.Empty);
            entity.Property(x => x.EntryVersion).HasDefaultValue(1);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.RunId, x.DocumentId })
                .IsUnique()
                .HasDatabaseName("ux_knowledge_citations_run_document");
            entity.HasIndex(x => new { x.RunId, x.CreatedAt })
                .HasDatabaseName("ix_knowledge_citations_run_created");

            entity.HasOne(x => x.Run)
                .WithMany(x => x.KnowledgeCitations)
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Document)
                .WithMany(x => x.Citations)
                .HasForeignKey(x => x.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Entry)
                .WithMany()
                .HasForeignKey(x => x.EntryId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<KnowledgeEntry>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Scope).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.SourceKind).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(KnowledgeLimits.MaxTitleLength).IsRequired();
            entity.Property(x => x.NormalizedTitle).HasMaxLength(KnowledgeLimits.MaxTitleLength).IsRequired();
            entity.Property(x => x.Body).HasMaxLength(KnowledgeLimits.MaxBodyLength).IsRequired();
            entity.Property(x => x.Author).HasMaxLength(KnowledgeLimits.MaxAuthorLength).IsRequired();
            entity.Property(x => x.ApprovedBy).HasMaxLength(KnowledgeLimits.MaxApprovedByLength);
            entity.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.EmbeddingVector).HasColumnType("real[]");
            entity.Property(x => x.EmbeddingModel).HasMaxLength(200);
            entity.Property(x => x.EmbeddingStatus)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired()
                .HasDefaultValue("NotRequested");
            entity.Property(x => x.EmbeddingFailure).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.EmbeddingError).HasMaxLength(2000);
            entity.Property(x => x.Pinned).HasDefaultValue(false);
            entity.Property(x => x.Version).HasDefaultValue(1);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            var tagsConverter = new ValueConverter<List<string>, string>(
                tags => JsonSerializer.Serialize(tags, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<string>>(json, DependsOnJsonOptions) ?? new List<string>());
            var tagsComparer = new ValueComparer<List<string>>(
                (left, right) => left!.SequenceEqual(right!, StringComparer.Ordinal),
                tags => tags.Aggregate(0, (hash, tag) => HashCode.Combine(hash, tag)),
                tags => tags.ToList());

            entity.Property(x => x.Tags)
                .HasColumnType("jsonb")
                .HasConversion(tagsConverter, tagsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            // Role scope is exactly the role-scoped rows; project scope carries no role.
            entity.ToTable(table => table.HasCheckConstraint(
                "ck_knowledge_entries_scope_role",
                "(\"Scope\" = 'Role' AND \"RoleId\" IS NOT NULL) OR (\"Scope\" = 'Project' AND \"RoleId\" IS NULL)"));

            entity.HasIndex(x => new { x.ProjectId, x.Scope, x.Status })
                .HasDatabaseName("ix_knowledge_entries_project_scope_status");
            entity.HasIndex(x => new { x.ProjectId, x.Status, x.UpdatedAt })
                .HasDatabaseName("ix_knowledge_entries_project_status_updated");

            // One active entry per role. Historical (superseded/archived) rows are exempt so the
            // replacement can become active without deleting the old row.
            entity.HasIndex(x => new { x.ProjectId, x.RoleId })
                .IsUnique()
                .HasFilter("\"Scope\" = 'Role' AND \"Status\" = 'Active'")
                .HasDatabaseName("ux_knowledge_entries_project_role_active");

            // Exact duplicate active project-scope titles are refused by the database as the last
            // fence; near duplicates are turned into revision proposals by the service. Role
            // entries are deduped by project and role instead, so the same title may be active for
            // two different roles in one project.
            entity.HasIndex(x => new { x.ProjectId, x.NormalizedTitle })
                .IsUnique()
                .HasFilter("\"Scope\" = 'Project' AND \"Status\" = 'Active'")
                .HasDatabaseName("ux_knowledge_entries_active_title");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Role)
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(x => x.SupersededBy)
                .WithMany()
                .HasForeignKey(x => x.SupersededById)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(x => x.RevisionOf)
                .WithMany()
                .HasForeignKey(x => x.RevisionOfEntryId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<KnowledgeEntryVersion>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(KnowledgeLimits.MaxTitleLength).IsRequired();
            entity.Property(x => x.NormalizedTitle).HasMaxLength(KnowledgeLimits.MaxTitleLength).IsRequired();
            entity.Property(x => x.Body).HasMaxLength(KnowledgeLimits.MaxBodyLength).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Author).HasMaxLength(KnowledgeLimits.MaxAuthorLength).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();

            var tagsConverter = new ValueConverter<List<string>, string>(
                tags => JsonSerializer.Serialize(tags, DependsOnJsonOptions),
                json => JsonSerializer.Deserialize<List<string>>(json, DependsOnJsonOptions) ?? new List<string>());
            var tagsComparer = new ValueComparer<List<string>>(
                (left, right) => left!.SequenceEqual(right!, StringComparer.Ordinal),
                tags => tags.Aggregate(0, (hash, tag) => HashCode.Combine(hash, tag)),
                tags => tags.ToList());

            entity.Property(x => x.Tags)
                .HasColumnType("jsonb")
                .HasConversion(tagsConverter, tagsComparer)
                .IsRequired()
                .HasDefaultValueSql("'[]'::jsonb");

            // A version number is unique per entry and is never reused.
            entity.HasIndex(x => new { x.KnowledgeEntryId, x.Version })
                .IsUnique()
                .HasDatabaseName("ux_knowledge_versions_entry_version");

            entity.HasOne(x => x.Entry)
                .WithMany(x => x.Versions)
                .HasForeignKey(x => x.KnowledgeEntryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<KnowledgeEntryAudit>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Action).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Actor).HasMaxLength(KnowledgeLimits.MaxActorNameLength).IsRequired();
            entity.Property(x => x.Detail).HasMaxLength(KnowledgeLimits.MaxAuditDetailLength);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.KnowledgeEntryId, x.CreatedAt })
                .HasDatabaseName("ix_knowledge_audits_entry_created");

            entity.HasOne(x => x.Entry)
                .WithMany(x => x.Audits)
                .HasForeignKey(x => x.KnowledgeEntryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DesignStudy>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Brief).HasMaxLength(20000).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Round).HasDefaultValue(1);
            entity.Property(x => x.MaxRounds).HasDefaultValue(3);
            entity.Property(x => x.VariantCount).HasDefaultValue(3);
            entity.Property(x => x.SelectedVariantHash).HasMaxLength(64);
            entity.Property(x => x.BranchName).HasMaxLength(200);
            entity.Property(x => x.BaseCommit).HasMaxLength(64);
            entity.Property(x => x.BranchRetained).HasDefaultValue(false);
            entity.Property(x => x.AdapterKey).HasMaxLength(40).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // One study per design task and at most one implementation task per study.
            entity.HasIndex(x => x.TaskId)
                .IsUnique()
                .HasDatabaseName("ux_design_studies_task");
            entity.HasIndex(x => x.ImplementationTaskId)
                .IsUnique()
                .HasFilter("\"ImplementationTaskId\" IS NOT NULL")
                .HasDatabaseName("ux_design_studies_implementation_task");
            entity.HasIndex(x => new { x.ProjectId, x.Status })
                .HasDatabaseName("ix_design_studies_project_status");

            entity.HasOne(x => x.Project)
                .WithMany(x => x.DesignStudies)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Task)
                .WithOne(x => x.DesignStudy)
                .HasForeignKey<DesignStudy>(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.ImplementationTask)
                .WithMany()
                .HasForeignKey(x => x.ImplementationTaskId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DesignVariant>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Rationale).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.ComponentPath).HasMaxLength(500);
            entity.Property(x => x.RenderPath).HasMaxLength(500);
            entity.Property(x => x.CssPath).HasMaxLength(500);
            entity.Property(x => x.ContentHash).HasMaxLength(64);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();

            // Three slots per round are the durable fence behind the service limit, and a
            // repeated write for the same slot is the same variant, not a fourth one.
            entity.HasIndex(x => new { x.StudyId, x.Round, x.Index })
                .IsUnique()
                .HasDatabaseName("ux_design_variants_study_round_index");

            entity.HasOne(x => x.Study)
                .WithMany(x => x.Variants)
                .HasForeignKey(x => x.StudyId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DesignComment>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AuthorKind).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(x => x.Body).HasMaxLength(4000).IsRequired();
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.StudyId, x.CreatedAt })
                .HasDatabaseName("ix_design_comments_study_created");

            entity.HasOne(x => x.Study)
                .WithMany(x => x.Comments)
                .HasForeignKey(x => x.StudyId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Variant)
                .WithMany()
                .HasForeignKey(x => x.VariantId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DesignDecision>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Decision).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Note).HasMaxLength(4000);
            entity.Property(x => x.VariantHash).HasMaxLength(64);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.HasIndex(x => new { x.StudyId, x.CreatedAt })
                .HasDatabaseName("ix_design_decisions_study_created");

            // Approval is idempotent at the database level: one study can never hold two approve
            // rows, even if two requests race.
            entity.HasIndex(x => x.StudyId)
                .IsUnique()
                .HasFilter("\"Decision\" = 'Approve'")
                .HasDatabaseName("ux_design_decisions_study_approve");

            entity.HasOne(x => x.Study)
                .WithMany(x => x.Decisions)
                .HasForeignKey(x => x.StudyId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne<DesignVariant>()
                .WithMany()
                .HasForeignKey(x => x.VariantId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DesignPreviewSession>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.TokenHash).HasMaxLength(64);
            entity.Property(x => x.ContainerId).HasMaxLength(128);
            entity.Property(x => x.InstanceUrl).HasMaxLength(300);
            entity.Property(x => x.LastError).HasMaxLength(1000);
            entity.Property(x => x.StartedAt).IsRequired();
            entity.Property(x => x.ExpiresAt).IsRequired();

            // One active session per study is the durable fence behind the service rule; a failed
            // stop keeps the row active until the instance is confirmed gone. A stopped or failed
            // start stays as audit history without blocking a new session.
            entity.HasIndex(x => x.StudyId)
                .IsUnique()
                .HasFilter("\"Status\" IN ('Starting', 'Ready', 'StopFailed')")
                .HasDatabaseName("ux_design_preview_sessions_study_active");
            entity.HasIndex(x => new { x.StudyId, x.StartedAt })
                .HasDatabaseName("ix_design_preview_sessions_study_started");

            entity.HasOne(x => x.Study)
                .WithMany()
                .HasForeignKey(x => x.StudyId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Variant)
                .WithMany()
                .HasForeignKey(x => x.VariantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectAudit>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Scope).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Mode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Summary).IsRequired();
            entity.Property(x => x.FocusNote).HasMaxLength(2000);
            entity.Property(x => x.AutoThreshold).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.CreatedBy).HasMaxLength(200).IsRequired();
            entity.Property(x => x.FindingCount).HasDefaultValue(0);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            // One audit task owns exactly one report. The unique index is the durable fence behind
            // the start action and a retried run; a second row for the same task is never valid.
            entity.HasIndex(x => x.AuditTaskId)
                .IsUnique()
                .HasDatabaseName("ux_project_audits_audit_task");

            entity.HasIndex(x => new { x.ProjectId, x.CreatedAt })
                .HasDatabaseName("ix_project_audits_project_created");

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Audits)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.AuditTask)
                .WithOne(x => x.AuditReport)
                .HasForeignKey<ProjectAudit>(x => x.AuditTaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.CreatedByAccount)
                .WithMany()
                .HasForeignKey(x => x.CreatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AuditFinding>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Severity).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Area).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Evidence).IsRequired();
            entity.Property(x => x.Impact).IsRequired();
            entity.Property(x => x.SuggestedFix).IsRequired();
            entity.Property(x => x.TestGap).IsRequired();
            entity.Property(x => x.SuggestedRole).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Priority).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.DismissReason).HasMaxLength(2000);
            entity.Property(x => x.CreatedAt).IsRequired();
            entity.Property(x => x.UpdatedAt).IsRequired();

            entity.HasIndex(x => new { x.ProjectAuditId, x.Severity, x.Status })
                .HasDatabaseName("ix_audit_findings_audit_severity_status");
            entity.HasIndex(x => new { x.ProjectId, x.CreatedAt })
                .HasDatabaseName("ix_audit_findings_project_created");

            // A remediation task belongs to one finding. The unique nullable index is the durable
            // fence behind the service's transaction and makes a duplicate link impossible.
            entity.HasIndex(x => x.RemediationTaskId)
                .IsUnique()
                .HasDatabaseName("ux_audit_findings_remediation_task");

            entity.HasOne(x => x.Project)
                .WithMany()
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.ProjectAudit)
                .WithMany(x => x.Findings)
                .HasForeignKey(x => x.ProjectAuditId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.RemediationTask)
                .WithMany()
                .HasForeignKey(x => x.RemediationTaskId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
