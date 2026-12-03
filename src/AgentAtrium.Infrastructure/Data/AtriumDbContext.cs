using System.Text.Json;
using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AgentAtrium.Infrastructure.Data;

public sealed class AtriumDbContext(DbContextOptions<AtriumDbContext> options) : DbContext(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<AgentInstance> Agents => Set<AgentInstance>();
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<ProjectLoop> ProjectLoops => Set<ProjectLoop>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunEvent> RunEvents => Set<RunEvent>();
    public DbSet<Approval> Approvals => Set<Approval>();

    private static readonly JsonSerializerOptions DependsOnJsonOptions = new(JsonSerializerDefaults.Web);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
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
            entity.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<Role>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.AgentName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Model).HasMaxLength(200);
            entity.Property(x => x.SystemPrompt).IsRequired();
            entity.Property(x => x.PermissionsJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<AgentInstance>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Initials).HasMaxLength(8).IsRequired();
            entity.Property(x => x.Color).HasMaxLength(16).IsRequired();
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.CurrentTask).HasMaxLength(500);
            entity.Property(x => x.CostToday).HasPrecision(18, 4);
            entity.HasIndex(x => new { x.ProjectId, x.DeskIndex }).IsUnique();
            entity.HasIndex(x => x.RoleId);

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Role)
                .WithMany(x => x.Agents)
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskItem>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(300).IsRequired();
            entity.Property(x => x.Description).IsRequired();
            entity.Property(x => x.AcceptanceCriteria).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Priority).HasDefaultValue(3);
            entity.Property(x => x.AvailableAt).IsRequired().HasDefaultValueSql("now()");
            entity.Property(x => x.LeaseOwner).HasMaxLength(200);
            entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(64);
            entity.Property(x => x.WorkScope).HasMaxLength(120);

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

            entity.HasOne(x => x.Project)
                .WithMany(x => x.Tasks)
                .HasForeignKey(x => x.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Role)
                .WithMany()
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.SetNull);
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
            entity.Property(x => x.Summary);
            entity.HasIndex(x => new { x.TaskId, x.StartedAt });
            entity.HasIndex(x => x.OpenCodeSessionId);

            entity.HasOne(x => x.Task)
                .WithMany(x => x.Runs)
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Agent)
                .WithMany(x => x.Runs)
                .HasForeignKey(x => x.AgentInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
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

        modelBuilder.Entity<Approval>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(80).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => new { x.RunId, x.Status });

            entity.HasOne(x => x.Run)
                .WithMany(x => x.Approvals)
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
