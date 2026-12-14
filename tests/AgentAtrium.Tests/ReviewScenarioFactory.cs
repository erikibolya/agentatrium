using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Infrastructure.Processes;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests;

/// <summary>
/// Builds a real review artifact: a toy repository, a linked run worktree on its atrium branch, a
/// committed change, a Succeeded run and a persisted reviewer verdict. The decision service tests
/// and the review HTTP tests use the same fixture so the merge and prune assertions are real git.
/// </summary>
internal static class ReviewScenarioFactory
{
    public const string ChangeFile = "reviewed-change.txt";
    public const string ConflictFile = "conflict.txt";

    public static async Task<ReviewScenario> SeedAsync(
        DatabaseHarness database,
        ToyRepoFixture repo,
        WorkItemStatus taskStatus = WorkItemStatus.Review,
        int attempts = 1,
        int agentAttempts = -1,
        int maxAttempts = 3,
        ReviewVerdict reviewerVerdict = ReviewVerdict.Reject,
        string reviewerFeedback = "Add the missing regression test.",
        string? reviewerSummary = null,
        bool includeConflictFile = false,
        string? deleteFileOnRun = null,
        string? reviewerErrorCode = null,
        string? reviewerError = null,
        bool withOrchestrator = false,
        IReadOnlyList<ReviewFinding>? reviewerFindings = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        var project = new Project
        {
            Name = "decision-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now
        };

        var programmer = new Role
        {
            Name = "programmer-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build one task.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };

        var reviewer = new Role
        {
            Name = "Reviewer",
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review the diff. Read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Decision Builder",
            Initials = "DB",
            Color = "#67e8f9",
            DeskIndex = 0
        };

        Role? orchestrator = null;
        AgentInstance? orchestratorAgent = null;
        if (withOrchestrator)
        {
            orchestrator = new Role
            {
                Name = "Orchestrator",
                AgentName = "orchestrator",
                Model = "fake/fake-model",
                SystemPrompt = "Plan the goal into child tasks.",
                PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
            };
            orchestratorAgent = new AgentInstance
            {
                Project = project,
                Role = orchestrator,
                DisplayName = "Decision Orchestrator",
                Initials = "DO",
                Color = "#38bdf8",
                DeskIndex = 1
            };
        }

        var task = new TaskItem
        {
            Project = project,
            Role = programmer,
            Title = "Review the decision path",
            Description = "A reviewed change is approved or rejected by a human.",
            AcceptanceCriteria = "The merge and prune evidence is persisted.",
            Status = taskStatus,
            Priority = 1,
            Attempts = attempts,
            AgentAttempts = agentAttempts >= 0 ? agentAttempts : attempts,
            MaxAttempts = maxAttempts,
            CreatedAt = now,
            AvailableAt = now.AddMinutes(-1),
            StartedAt = now.AddMinutes(-1)
        };

        await using (var db = database.CreateDbContext())
        {
            db.AddRange(project, programmer, reviewer, agent, task);
            if (orchestrator is not null && orchestratorAgent is not null)
            {
                db.AddRange(orchestrator, orchestratorAgent);
            }

            await db.SaveChangesAsync();
        }

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var ensured = await worktrees.EnsureWithResultAsync(project, task);
        var handle = ensured.Handle;

        await File.WriteAllTextAsync(
            Path.Combine(handle.Path, ChangeFile),
            "the reviewed change\n");
        await File.WriteAllTextAsync(
            Path.Combine(handle.Path, "verified.marker"),
            "verified\n");

        if (includeConflictFile)
        {
            await File.WriteAllTextAsync(
                Path.Combine(handle.Path, ConflictFile),
                "the run branch version\n");
        }

        if (!string.IsNullOrWhiteSpace(deleteFileOnRun))
        {
            // A reviewed run that deliberately deletes a file produces a modify/delete conflict
            // when the default branch changes the same file. Git's -X strategy cannot resolve it.
            File.Delete(Path.Combine(handle.Path, deleteFileOnRun));
        }

        var commitSha = await worktrees.CommitAllAsync(handle, "feat: reviewed change");
        var diffStat = await worktrees.DiffStatAgainstBaseAsync(handle);

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = agent.Id,
            OpenCodeSessionId = "ses_decision_" + suffix,
            Status = RunStatus.Succeeded,
            Attempt = attempts,
            WorktreePath = handle.Path,
            BranchName = handle.Branch,
            CommitSha = commitSha,
            DiffStat = diffStat,
            VerifyCommand = project.VerifyCommand,
            VerifyExitCode = 0,
            VerifyStdout = "verified\n",
            VerifyStderr = string.Empty,
            VerifyDurationMs = 12,
            StartedAt = now.AddMinutes(-2),
            EndedAt = now.AddMinutes(-1),
            CostUsd = 0.01m,
            Tokens = 100,
            Summary = "A reviewed change was committed."
        };

        var reviewPayload = new ReviewApprovalPayload
        {
            TaskId = task.Id,
            RunId = run.Id,
            Attempt = run.Attempt,
            Verdict = reviewerVerdict,
            Summary = reviewerSummary ?? (reviewerVerdict == ReviewVerdict.Approve
                ? "The change meets the criteria."
                : "The change needs another test."),
            Findings = reviewerFindings ??
            [
                new ReviewFinding(
                    ChangeFile,
                    1,
                    reviewerVerdict == ReviewVerdict.Approve
                        ? ReviewFindingSeverity.Nit
                        : ReviewFindingSeverity.Major,
                    reviewerFeedback)
            ],
            Feedback = reviewerFeedback,
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = reviewer.Name,
                AgentName = reviewer.AgentName,
                Model = reviewer.Model,
                SessionId = "ses_review_" + suffix,
                Directory = handle.Path,
                ReadOnly = true
            },
            CommitSha = commitSha,
            BranchName = handle.Branch,
            WorktreePath = handle.Path,
            DiffStat = diffStat,
            Verify = new ReviewVerifyEvidence(project.VerifyCommand, 0, 12, "verified\n", string.Empty),
            ErrorCode = reviewerErrorCode,
            Error = reviewerError,
            CreatedAt = now.AddMinutes(-1),
            CostUsd = 0.01m,
            Tokens = 200
        };

        var reviewApproval = new Approval
        {
            RunId = run.Id,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(reviewPayload),
            Status = reviewerVerdict == ReviewVerdict.Approve
                ? ApprovalStatus.Approved
                : ApprovalStatus.Rejected,
            CreatedAt = now.AddMinutes(-1),
            DecidedAt = now.AddMinutes(-1)
        };

        await using (var db = database.CreateDbContext())
        {
            db.Runs.Add(run);
            db.Approvals.Add(reviewApproval);
            await db.SaveChangesAsync();
        }

        return new ReviewScenario(
            project,
            programmer,
            reviewer,
            agent,
            task,
            run,
            handle,
            commitSha,
            diffStat,
            reviewApproval,
            orchestrator,
            orchestratorAgent);
    }

    /// <summary>
    /// Adds one earlier run and an automatic reviewer reject decision for the same task. The
    /// previous run is attempt <c>Attempts - 1</c>, so the current run remains the latest. The
    /// decision payload intentionally omits the signature field, proving the policy can re-hash an
    /// older decision written before the signature existed.
    /// </summary>
    public static async Task<Approval> AddPriorReviewDecisionAsync(
        DatabaseHarness database,
        ReviewScenario scenario,
        string reviewerFeedback,
        string reviewerSummary,
        IReadOnlyList<ReviewFinding>? findings = null,
        string? reviewerErrorCode = null,
        string? reviewerError = null)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = database.CreateDbContext();

        var attempt = Math.Max(1, scenario.Task.Attempts - 1);
        var run = new Run
        {
            TaskId = scenario.Task.Id,
            AgentInstanceId = scenario.Agent.Id,
            Status = RunStatus.Failed,
            FailureReason = RunFailureReason.Timeout.ToString(),
            Attempt = attempt,
            WorktreePath = scenario.Handle.Path,
            BranchName = scenario.Handle.Branch,
            CommitSha = scenario.CommitSha,
            StartedAt = now.AddMinutes(-4),
            EndedAt = now.AddMinutes(-3),
            Feedback = reviewerFeedback
        };

        var payload = new ReviewDecisionPayload
        {
            TaskId = scenario.Task.Id,
            RunId = run.Id,
            Decision = ReviewDecisionKind.Reject,
            Actor = ReviewActors.Supervisor,
            ReviewerVerdict = ReviewVerdict.Reject,
            ReviewerSummary = reviewerSummary,
            ReviewerFeedback = reviewerFeedback,
            ReviewerFindings = findings ?? [],
            ReviewerErrorCode = reviewerErrorCode,
            ReviewerError = reviewerError,
            DecidedAt = now.AddMinutes(-3)
        };

        var approval = new Approval
        {
            RunId = run.Id,
            Kind = ReviewSchema.DecisionKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = ApprovalStatus.Rejected,
            CreatedAt = now.AddMinutes(-3),
            DecidedAt = now.AddMinutes(-3)
        };

        db.Runs.Add(run);
        db.Approvals.Add(approval);
        await db.SaveChangesAsync();
        return approval;
    }

    public static ReviewService CreateService(
        DatabaseHarness database,
        TimeProvider time,
        IWorktreeService? worktrees = null,
        SupervisorOptions? options = null,
        AgentAtrium.Core.Knowledge.IKnowledgeAutoCurator? knowledgeAutoCurator = null,
        ITaskSupersessionReconciler? supersededTasks = null) =>
        new(
            database.CreateFactory(),
            CreateCoordinator(database, time, worktrees, options, knowledgeAutoCurator, supersededTasks));

    public static ReviewDecisionCoordinator CreateCoordinator(
        DatabaseHarness database,
        TimeProvider time,
        IWorktreeService? worktrees = null,
        SupervisorOptions? options = null,
        AgentAtrium.Core.Knowledge.IKnowledgeAutoCurator? knowledgeAutoCurator = null,
        ITaskSupersessionReconciler? supersededTasks = null)
    {
        var factory = database.CreateFactory();
        return new ReviewDecisionCoordinator(
            factory,
            worktrees ?? new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new ProcessCommandRunner(),
            new AgentAtrium.Infrastructure.Data.RunEventStore(factory, time),
            Options.Create(options ?? new SupervisorOptions
            {
                RetryBackoffSeconds = 0,
                ReviewerRoleName = "Reviewer"
            }),
            new SupervisorSignal(time),
            new SupervisorEvents(NullLogger<SupervisorEvents>.Instance),
            time,
            NullLogger<ReviewDecisionCoordinator>.Instance,
            knowledgeAutoCurator: knowledgeAutoCurator,
            supersededTasks: supersededTasks);
    }

    public static ReviewEvidenceStore CreateEvidenceStore() =>
        new(NullLogger<ReviewEvidenceStore>.Instance);
}

internal sealed record ReviewScenario(
    Project Project,
    Role Programmer,
    Role Reviewer,
    AgentInstance Agent,
    TaskItem Task,
    Run Run,
    WorktreeHandle Handle,
    string CommitSha,
    string DiffStat,
    Approval ReviewApproval,
    Role? Orchestrator = null,
    AgentInstance? OrchestratorAgent = null);
