using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Seeds the lifecycle fixture with a parent/child task pair, one run per task, run events,
/// approvals, a loop row and optionally a real worktree/branch and evidence/intake directories.
/// The same row ids are handed back so a test can audit that a delete removed exactly them.
/// </summary>
internal sealed record SeededLifecycleProject(
    Project Project,
    Role Role,
    AgentInstance Agent,
    TaskItem ParentTask,
    TaskItem ChildTask,
    Run ParentRun,
    Run ChildRun,
    RunEvent ParentEvent,
    RunEvent ChildEvent,
    Approval ParentApproval,
    Approval ChildApproval,
    ProjectLoop? Loop,
    string? WorktreePath,
    string? BranchName,
    string? EvidenceDirectory,
    string? IntakeDirectory)
{
    public Guid TaskIdForParentChildPair => ParentTask.Id;
}

internal static class ProjectLifecycleTestSupport
{
    public static async Task<SeededLifecycleProject> SeedAsync(
        AtriumDbContext db,
        string name,
        DateTimeOffset createdAt,
        string? repoPath = null,
        DateTimeOffset? archivedAt = null,
        LoopStatus? loopStatus = null,
        bool withWorktree = false,
        bool activeRun = false,
        string? liveLeaseOwner = null,
        DateTimeOffset? liveLeaseUntil = null,
        ToyRepoFixture? repo = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var project = new Project
        {
            Name = name,
            RepoPath = repoPath ?? Path.Combine(Path.GetTempPath(), "agentatrium-lifecycle", suffix),
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = "call \"verify.cmd\"",
            CreatedAt = createdAt,
            ArchivedAt = archivedAt
        };

        var role = new Role
        {
            Name = "role-" + suffix,
            AgentName = "agent",
            Model = "provider/model",
            SystemPrompt = "test",
            PermissionsJson = "{}"
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Agent " + suffix[..6],
            Initials = "AG",
            Color = "#38bdf8",
            DeskIndex = 0,
            State = AgentState.Working,
            CurrentTask = "parent-" + suffix
        };

        var parent = new TaskItem
        {
            Project = project,
            Role = role,
            Title = "parent-" + suffix,
            Description = "parent task",
            AcceptanceCriteria = "parent is done",
            Status = WorkItemStatus.Done,
            Priority = 1,
            CreatedAt = createdAt.AddMinutes(-10),
            CompletedAt = createdAt.AddMinutes(-5),
            WorkScope = "scope-" + suffix
        };

        var child = new TaskItem
        {
            Project = project,
            Role = role,
            ParentTask = parent,
            ParentTaskId = parent.Id,
            Title = "child-" + suffix,
            Description = "child task",
            AcceptanceCriteria = "child is ready",
            Status = WorkItemStatus.Ready,
            Priority = 2,
            CreatedAt = createdAt.AddMinutes(-4),
            DependsOnTaskIds = [parent.Id],
            WorkScope = "scope-" + suffix
        };

        if (liveLeaseOwner is not null)
        {
            child.Status = WorkItemStatus.Running;
            child.Attempts = 1;
            child.LeaseOwner = liveLeaseOwner;
            child.LeaseUntil = liveLeaseUntil ?? createdAt.AddMinutes(5);
        }

        db.AddRange(project, role, agent, parent, child);
        await db.SaveChangesAsync();

        var parentRun = new Run
        {
            Task = parent,
            AgentInstanceId = agent.Id,
            OpenCodeSessionId = "ses-parent-" + suffix,
            Status = activeRun ? RunStatus.Running : RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = createdAt.AddMinutes(1),
            EndedAt = activeRun ? null : createdAt.AddMinutes(2),
            WorktreePath = null,
            BranchName = null
        };

        var childRun = new Run
        {
            Task = child,
            AgentInstanceId = agent.Id,
            OpenCodeSessionId = "ses-child-" + suffix,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            StartedAt = createdAt.AddMinutes(2),
            EndedAt = createdAt.AddMinutes(3)
        };

        db.Runs.AddRange(parentRun, childRun);
        await db.SaveChangesAsync();

        var parentEvent = new RunEvent
        {
            Run = parentRun,
            Type = "run.succeeded",
            PayloadJson = "{}",
            CreatedAt = createdAt.AddMinutes(2)
        };
        var childEvent = new RunEvent
        {
            Run = childRun,
            Type = "run.succeeded",
            PayloadJson = "{}",
            CreatedAt = createdAt.AddMinutes(3)
        };
        var parentApproval = new Approval
        {
            Run = parentRun,
            Kind = "review",
            PayloadJson = "{}",
            Status = ApprovalStatus.Approved,
            CreatedAt = createdAt.AddMinutes(2),
            DecidedAt = createdAt.AddMinutes(2)
        };
        var childApproval = new Approval
        {
            Run = childRun,
            Kind = "review.decision",
            PayloadJson = "{}",
            Status = ApprovalStatus.Approved,
            CreatedAt = createdAt.AddMinutes(3),
            DecidedAt = createdAt.AddMinutes(3)
        };

        db.RunEvents.AddRange(parentEvent, childEvent);
        db.Approvals.AddRange(parentApproval, childApproval);

        ProjectLoop? loop = null;
        if (loopStatus is { } status)
        {
            loop = new ProjectLoop
            {
                ProjectId = project.Id,
                Status = status,
                StartedAt = status == LoopStatus.Running ? createdAt.AddMinutes(1) : null,
                UpdatedAt = createdAt.AddMinutes(2),
                UpdatedBy = ProjectLoopActors.Human,
                LastHeartbeatAt = status == LoopStatus.Running ? createdAt.AddMinutes(2) : null
            };
            db.ProjectLoops.Add(loop);
        }

        await db.SaveChangesAsync();

        string? worktreePath = null;
        string? branchName = null;
        if (withWorktree)
        {
            if (repo is null)
            {
                throw new ArgumentException("A repository is required for a worktree fixture.", nameof(repo));
            }

            var taskKey = parent.Id.ToString("N");
            branchName = "atrium/" + taskKey;
            worktreePath = Path.Combine(repo.Path, ".atrium", "worktrees", taskKey);
            Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);
            var add = repo.RunGit("worktree", "add", "-b", branchName, worktreePath, ToyRepoFixture.BaseBranch);
            if (!add.Succeeded)
            {
                throw new InvalidOperationException("Could not create the lifecycle worktree: " + add);
            }

            parentRun.WorktreePath = worktreePath;
            parentRun.BranchName = branchName;
            await db.SaveChangesAsync();
        }

        string? evidenceDirectory = null;
        string? intakeDirectory = null;
        if (repoPath is not null)
        {
            evidenceDirectory = Path.Combine(repoPath, ".atrium", "evidence", parentRun.Id.ToString());
            intakeDirectory = Path.Combine(repoPath, ".atrium", "intake", parent.Id.ToString());
            Directory.CreateDirectory(evidenceDirectory);
            Directory.CreateDirectory(intakeDirectory);
            await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "outcome.json"), "{\"status\":\"ok\"}");
            await File.WriteAllTextAsync(Path.Combine(intakeDirectory, "request.md"), "# retained request");
        }

        return new SeededLifecycleProject(
            project,
            role,
            agent,
            parent,
            child,
            parentRun,
            childRun,
            parentEvent,
            childEvent,
            parentApproval,
            childApproval,
            loop,
            worktreePath,
            branchName,
            evidenceDirectory,
            intakeDirectory);
    }

    public static ProjectLifecycleService CreateService(
        IDbContextFactory<AtriumDbContext> factory,
        TimeProvider clock,
        IOpenCodeClient? openCodeClient = null,
        IOpenCodeRunApi? runApi = null,
        IWorktreeService? worktrees = null) =>
        new(
            factory,
            new ProjectLoopStore(factory, clock),
            worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            openCodeClient ?? new EmptyOpenCodeClient(),
            runApi ?? new RecordingOpenCodeRunApi(),
            new SupervisorSignal(clock),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            clock,
            NullLogger<ProjectLifecycleService>.Instance);
}

internal sealed class EmptyOpenCodeClient : IOpenCodeClient
{
    public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new OpenCodeHealth(true, "test", null));

    public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

    public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
        string sessionId,
        int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new OpenCodeSessionTranscript(sessionId, [], DateTimeOffset.UtcNow));
}

internal sealed class RecordingOpenCodeRunApi : IOpenCodeRunApi
{
    public List<string> InterruptedSessionIds { get; } = [];

    public Task<OpenCodeCreatedSession> CreateSessionAsync(
        string directory,
        string title,
        OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task SetAgentAsync(
        string sessionId,
        string agent,
        OpenCodeModelRef? model,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task PromptAsync(
        string sessionId,
        string text,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task WaitAsync(
        string sessionId,
        DateTimeOffset deadline,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OpenCodeMessages> GetMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OpenCodeStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<OpenCodeDiff> GetDiffAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task InterruptAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        InterruptedSessionIds.Add(sessionId);
        return Task.CompletedTask;
    }
}
