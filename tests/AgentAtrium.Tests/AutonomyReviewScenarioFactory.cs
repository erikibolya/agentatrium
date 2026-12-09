using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using AgentAtrium.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests;

/// <summary>
/// Builds a real autonomy session with one worktree, commit and reviewer verdict per feature. The
/// service, API and page tests share it so the approve merge, reject block and request-changes
/// requeue assertions all run against persisted rows and real git.
/// </summary>
internal static class AutonomyReviewScenarioFactory
{
    public const string SessionReportTitle = "Session outcome";
    public const string SessionReportBody =
        "Two features were implemented and reviewed. Both are waiting for a human decision.";

    public static async Task<AutonomyReviewScenario> SeedAsync(
        DatabaseHarness database,
        ToyRepoFixture repo,
        int features = 2,
        ReviewVerdict reviewerVerdict = ReviewVerdict.Approve,
        string reviewerFeedback = "Ship it.",
        string? reviewerSummary = null,
        bool includeEvidence = false,
        int verifyExitCode = 0)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var evidenceRoot = Path.Combine(repo.Path, "server-evidence");

        var project = new Project
        {
            Name = "autonomy-project-" + suffix,
            RepoPath = repo.Path,
            DefaultBranch = ToyRepoFixture.BaseBranch,
            VerifyCommand = repo.WorktreeVerifyCommandLine,
            CreatedAt = now,
            ReviewMode = ReviewMode.Human
        };

        var programmer = new Role
        {
            Name = "programmer-" + suffix,
            AgentName = "build",
            Model = "fake/fake-model",
            SystemPrompt = "Build one feature.",
            PermissionsJson = """{"edit":"allow","shell":"ask","subagent":"deny"}"""
        };

        var reviewer = new Role
        {
            Name = "Reviewer-" + suffix,
            AgentName = "reviewer",
            Model = "fake/fake-model",
            SystemPrompt = "Review the diff. Read only.",
            PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}"""
        };

        var agent = new AgentInstance
        {
            Project = project,
            Role = programmer,
            DisplayName = "Autonomy Builder",
            Initials = "AB",
            Color = "#67e8f9",
            DeskIndex = 0
        };

        var schedule = new AutonomySchedule
        {
            Project = project,
            Name = "nightly-" + suffix,
            Objective = "Ship the next reviewed feature slice.",
            Recurrence = AutonomyRecurrence.OneOff,
            TimeZoneId = "UTC",
            StartAt = now.AddHours(-2),
            CreatedAt = now.AddHours(-3)
        };

        var session = new AutonomySession
        {
            Project = project,
            Schedule = schedule,
            OccurrenceKey = "oneoff-" + suffix,
            ScheduledFor = now.AddHours(-2),
            Status = AutonomySessionStatus.WaitingForDecision,
            Objective = "Ship the next reviewed feature slice.",
            CreatedAt = now.AddHours(-3),
            StartedAt = now.AddHours(-2),
            EndedAt = now.AddMinutes(-30),
            Summary = "Both features passed their reviewer."
        };

        var proposal = new AutonomyProposal
        {
            Session = session,
            Title = "Ship two reviewed features",
            Summary = "The session prepared two feature slices for human review.",
            Rationale = "Both slices are verified and reviewer-approved.",
            Status = AutonomyProposalStatus.Submitted,
            CreatedAt = now.AddHours(-2)
        };

        var reports = new[]
        {
            new AutonomyReport
            {
                Session = session,
                Kind = AutonomyReportKind.Progress,
                Title = "Progress update",
                Body = "The first feature was committed and sent to review.",
                Version = 1,
                CreatedAt = now.AddHours(-1)
            },
            new AutonomyReport
            {
                Session = session,
                Kind = AutonomyReportKind.Outcome,
                Title = SessionReportTitle,
                Body = SessionReportBody,
                Version = 2,
                CreatedAt = now.AddMinutes(-30)
            }
        };

        var tasks = new List<TaskItem>(features);
        for (var index = 0; index < features; index++)
        {
            tasks.Add(new TaskItem
            {
                Project = project,
                Role = programmer,
                Title = $"Feature {index + 1}: shipped slice",
                Description = $"The persisted summary of feature {index + 1}.",
                AcceptanceCriteria = $"Feature {index + 1} is verified and reviewed.",
                Status = WorkItemStatus.Review,
                Priority = 1,
                Attempts = 1,
                AgentAttempts = 1,
                MaxAttempts = 3,
                WorkScope = AutonomyWorkScope.ForSession(session.Id),
                AutonomySession = session,
                AutonomyProposal = proposal,
                CreatedAt = now.AddHours(-2).AddMinutes(index),
                AvailableAt = now.AddHours(-2),
                StartedAt = now.AddHours(-2)
            });
        }

        await using (var db = database.CreateDbContext())
        {
            db.AddRange(project, programmer, reviewer, agent, schedule, session, proposal);
            db.AutonomyReports.AddRange(reports);
            db.TaskItems.AddRange(tasks);
            await db.SaveChangesAsync();
        }

        var worktrees = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
        var evidence = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = evidenceRoot }));
        var featureScenarios = new List<AutonomyReviewFeature>(features);

        for (var index = 0; index < features; index++)
        {
            var task = tasks[index];
            var ensured = await worktrees.EnsureWithResultAsync(project, task);
            var handle = ensured.Handle;
            var fileName = $"feature-{index + 1}.txt";

            await File.WriteAllTextAsync(Path.Combine(handle.Path, fileName), $"feature {index + 1}\n");
            await File.WriteAllTextAsync(Path.Combine(handle.Path, "verified.marker"), "verified\n");

            var commitSha = await worktrees.CommitAllAsync(handle, $"feat: feature {index + 1}");
            var diffStat = await worktrees.DiffStatAgainstBaseAsync(handle);

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = agent.Id,
                OpenCodeSessionId = $"ses_autonomy_{suffix}_{index}",
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = handle.Path,
                BranchName = handle.Branch,
                CommitSha = commitSha,
                DiffStat = diffStat,
                VerifyCommand = project.VerifyCommand,
                VerifyExitCode = verifyExitCode,
                VerifyStdout = verifyExitCode == 0 ? "tests passed\n" : "tests failed\n",
                VerifyStderr = verifyExitCode == 0 ? string.Empty : "one test failed\n",
                VerifyDurationMs = 14,
                StartedAt = now.AddMinutes(-40 + index),
                EndedAt = now.AddMinutes(-30 + index),
                CostUsd = 0.02m,
                Tokens = 120,
                Summary = $"Feature {index + 1} is committed."
            };

            var reviewPayload = new ReviewApprovalPayload
            {
                TaskId = task.Id,
                RunId = run.Id,
                Attempt = run.Attempt,
                Verdict = reviewerVerdict,
                Summary = reviewerSummary ?? (reviewerVerdict == ReviewVerdict.Approve
                    ? "The feature meets its acceptance criteria."
                    : "The feature needs another test."),
                Findings =
                [
                    new ReviewFinding(
                        fileName,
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
                    SessionId = $"ses_review_{suffix}_{index}",
                    Directory = handle.Path,
                    ReadOnly = true
                },
                CommitSha = commitSha,
                BranchName = handle.Branch,
                WorktreePath = handle.Path,
                DiffStat = diffStat,
                Verify = new ReviewVerifyEvidence(
                    project.VerifyCommand,
                    verifyExitCode,
                    14,
                    "tests passed\n",
                    string.Empty),
                CreatedAt = now.AddMinutes(-20 + index),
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
                CreatedAt = now.AddMinutes(-20 + index),
                DecidedAt = now.AddMinutes(-20 + index)
            };

            if (includeEvidence)
            {
                var source = await evidence.PrepareAsync(handle.Path, workerId: null);
                await File.WriteAllBytesAsync(
                    Path.Combine(source, $"feature-{index + 1}-1440.png"),
                    [137, 80, 78, 71, (byte)(index + 1)]);
                await File.WriteAllTextAsync(
                    Path.Combine(source, ReviewEvidenceStore.ManifestFileName),
                    $$"""
                    {"items":[{"file":"feature-{{index + 1}}-1440.png","title":"Feature {{index + 1}} at 1440 px","caption":"The review page shows feature {{index + 1}}."}]}
                    """);
                await evidence.CaptureAsync(run);
            }

            await using (var db = database.CreateDbContext())
            {
                db.Runs.Add(run);
                db.Approvals.Add(reviewApproval);
                await db.SaveChangesAsync();
            }

            featureScenarios.Add(new AutonomyReviewFeature(
                task,
                run,
                handle,
                commitSha,
                diffStat,
                reviewApproval,
                fileName));
        }

        return new AutonomyReviewScenario(
            project,
            programmer,
            reviewer,
            agent,
            schedule,
            session,
            proposal,
            featureScenarios,
            evidenceRoot);
    }

    public static AutonomySessionReviewService CreateService(
        DatabaseHarness database,
        TimeProvider time,
        AutonomyReviewScenario scenario,
        IWorktreeService? worktrees = null,
        SupervisorOptions? options = null)
    {
        var factory = database.CreateFactory();
        var coordinator = ReviewScenarioFactory.CreateCoordinator(database, time, worktrees, options);
        var evidence = new ReviewEvidenceStore(
            NullLogger<ReviewEvidenceStore>.Instance,
            Options.Create(new ReviewEvidenceOptions { RootPath = scenario.EvidenceRoot }));

        return new AutonomySessionReviewService(
            factory,
            coordinator,
            evidence,
            new RunEventStore(factory, time),
            time,
            NullLogger<AutonomySessionReviewService>.Instance);
    }
}

internal sealed record AutonomyReviewFeature(
    TaskItem Task,
    Run Run,
    WorktreeHandle Handle,
    string CommitSha,
    string DiffStat,
    Approval ReviewApproval,
    string FileName);

internal sealed record AutonomyReviewScenario(
    Project Project,
    Role Programmer,
    Role Reviewer,
    AgentInstance Agent,
    AutonomySchedule Schedule,
    AutonomySession Session,
    AutonomyProposal Proposal,
    IReadOnlyList<AutonomyReviewFeature> Features,
    string EvidenceRoot);
