using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Infrastructure.Data;

public sealed class AtriumDbContext(DbContextOptions<AtriumDbContext> options) : DbContext(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<AgentInstance> Agents => Set<AgentInstance>();
    public DbSet<TaskItem> TaskItems => Set<TaskItem>();
    public DbSet<Run> Runs => Set<Run>();
    public DbSet<RunEvent> RunEvents => Set<RunEvent>();
    public DbSet<Approval> Approvals => Set<Approval>();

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
            entity.Property(x => x.BudgetUsd).HasPrecision(18, 2);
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

        modelBuilder.Entity<Run>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OpenCodeSessionId).HasMaxLength(200);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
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
