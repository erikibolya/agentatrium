using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Database;

namespace AgentAtrium.Tests;

/// <summary>
/// Seeds one autonomy session with a completed and a blocked task, both carrying a real run and a
/// persisted reviewer verdict. Tests use the same graph for the service, schema and HTTP surface so
/// the report assertions describe one durable scenario instead of three unrelated fixtures.
/// </summary>
internal static class AutonomyReportScenarioFactory
{
    public const string CompletedTitle = "Add the invoice parser";
    public const string BlockedTitle = "Migrate the receipt schema";
    public const string CompletedBranch = "atrium/completed";
    public const string BlockedBranch = "atrium/blocked";
    public const string CompletedCommit = "0123456789abcdef0123456789abcdef01234567";
    public const string BlockedCommit = "89abcdef0123456789abcdef0123456789abcdef";
    public const string VerifyCommand = "dotnet test AgentAtrium.slnx";
    public const string ScreenshotFile = "invoice-parser.png";
    public const string StoredScreenshotFile = "01-invoice-parser.png";
    public const string ScreenshotTitle = "Invoice parser";
    public const string ScreenshotCaption = "Parsed totals are shown after confirmation.";

    public static async Task<AutonomyReportScenario> SeedAsync(
        DatabaseHarness database,
        DateTimeOffset now,
        IReviewEvidenceStore? evidenceStore = null,
        bool includeEvidence = false,
        bool sessionEnded = true,
        string worktreePath = "C:\\worktrees\\autonomy-report",
        DateTimeOffset? scheduledFor = null,
        DateTimeOffset? scheduleStartAt = null,
        DateTimeOffset? sessionEndsAt = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var occurrence = scheduledFor ?? now.AddDays(-1);
        var project = new Project
        {
            Name = $"autonomy-report-{suffix}",
            RepoPath = worktreePath,
            DefaultBranch = "dev",
            VerifyCommand = VerifyCommand,
            CreatedAt = now.AddDays(-2)
        };
        var role = new Role
        {
            Name = $"autonomy-report-role-{suffix}",
            AgentName = "autonomy-builder",
            SystemPrompt = "Build autonomy work.",
            PermissionsJson = "{}"
        };
        var agent = new AgentInstance
        {
            Project = project,
            Role = role,
            DisplayName = "Autonomy Builder",
            Initials = "AB",
            Color = "#67e8f9",
            DeskIndex = 0
        };
        var schedule = new AutonomySchedule
        {
            Project = project,
            Name = $"nightly-{suffix}",
            Objective = "Keep the renovation ledger correct.",
            Recurrence = AutonomyRecurrence.Daily,
            TimeZoneId = "Europe/Prague",
            StartAt = scheduleStartAt ?? now.AddDays(-1),
            CreatedAt = now.AddDays(-2)
        };
        var session = new AutonomySession
        {
            Project = project,
            Schedule = schedule,
            OccurrenceKey = AutonomyScheduleCalculator.OccurrenceKey(schedule.Id, occurrence),
            ScheduledFor = occurrence,
            Status = sessionEnded ? AutonomySessionStatus.Completed : AutonomySessionStatus.Running,
            Objective = schedule.Objective,
            CreatedAt = occurrence,
            StartedAt = occurrence,
            EndsAt = sessionEndsAt,
            EndedAt = sessionEnded ? now : null
        };
        var proposal = new AutonomyProposal
        {
            Session = session,
            Title = "Correct the ledger",
            Summary = "Fix the invoice and receipt paths.",
            Rationale = "The last session found two broken imports.",
            Status = AutonomyProposalStatus.Accepted,
            CreatedAt = now.AddDays(-1)
        };

        var completedTask = new TaskItem
        {
            Project = project,
            Role = role,
            Title = CompletedTitle,
            Description = "Parse invoices.",
            AcceptanceCriteria = "Totals are confirmed.",
            Status = WorkItemStatus.Done,
            CreatedAt = now.AddDays(-1).AddMinutes(5),
            StartedAt = now.AddDays(-1).AddMinutes(10),
            CompletedAt = now.AddMinutes(-30),
            AutonomySession = session,
            AutonomyProposal = proposal,
            WorkScope = AutonomyWorkScope.ForSession(session.Id)
        };
        var blockedTask = new TaskItem
        {
            Project = project,
            Role = role,
            Title = BlockedTitle,
            Description = "Migrate receipts.",
            AcceptanceCriteria = "Old receipts load.",
            Status = WorkItemStatus.Blocked,
            CreatedAt = now.AddDays(-1).AddMinutes(6),
            StartedAt = now.AddDays(-1).AddMinutes(20),
            StopReason = TaskStopReason.MaxAttempts,
            StopDetail = "The receipt schema could not be read.",
            AutonomySession = session,
            AutonomyProposal = proposal,
            WorkScope = AutonomyWorkScope.ForSession(session.Id)
        };

        var completedRun = NewRun(
            completedTask,
            agent,
            now.AddDays(-1).AddMinutes(11),
            now.AddMinutes(-40),
            CompletedBranch,
            CompletedCommit,
            verifyExitCode: 0,
            verifyDurationMs: 1500,
            worktreePath: includeEvidence ? worktreePath : null);
        completedRun.Approvals.Add(NewReviewApproval(
            completedRun,
            completedTask,
            now.AddMinutes(-35),
            ReviewVerdict.Approve,
            "The parser matches the ledger.",
            ReviewFindingSeverity.Nit,
            "Use the shared money formatter."));

        var blockedRun = NewRun(
            blockedTask,
            agent,
            now.AddDays(-1).AddMinutes(21),
            now.AddMinutes(-20),
            BlockedBranch,
            BlockedCommit,
            verifyExitCode: 1,
            verifyDurationMs: 2400,
            worktreePath: null);
        blockedRun.Approvals.Add(NewReviewApproval(
            blockedRun,
            blockedTask,
            now.AddMinutes(-15),
            ReviewVerdict.Reject,
            "The migration loses the original currency.",
            ReviewFindingSeverity.Blocker,
            "Keep the original currency column."));

        await using (var db = database.CreateDbContext())
        {
            db.AddRange(project, role, agent, schedule, session, proposal, completedTask, blockedTask);
            db.AddRange(completedRun, blockedRun);
            await db.SaveChangesAsync();
        }

        if (includeEvidence && evidenceStore is not null)
        {
            Directory.CreateDirectory(worktreePath);
            var source = await evidenceStore.PrepareAsync(worktreePath, workerId: null);
            Directory.CreateDirectory(source);
            await File.WriteAllBytesAsync(
                Path.Combine(source, ScreenshotFile),
                [137, 80, 78, 71]);
            await File.WriteAllTextAsync(
                Path.Combine(source, ReviewEvidenceLimits.ManifestFileName),
                $"{{\"items\":[{{\"file\":\"{ScreenshotFile}\",\"title\":\"{ScreenshotTitle}\",\"caption\":\"{ScreenshotCaption}\"}}]}}");

            await using var db = database.CreateDbContext();
            var run = await db.Runs.FindAsync(completedRun.Id);
            await evidenceStore.CaptureAsync(run!);
        }

        return new AutonomyReportScenario(
            project,
            schedule,
            session,
            proposal,
            completedTask,
            completedRun,
            blockedTask,
            blockedRun);
    }

    private static Run NewRun(
        TaskItem task,
        AgentInstance agent,
        DateTimeOffset startedAt,
        DateTimeOffset endedAt,
        string branch,
        string commit,
        int verifyExitCode,
        int verifyDurationMs,
        string? worktreePath) => new()
    {
        Task = task,
        Agent = agent,
        Status = RunStatus.Succeeded,
        Attempt = 1,
        BranchName = branch,
        CommitSha = commit,
        VerifyCommand = VerifyCommand,
        VerifyExitCode = verifyExitCode,
        VerifyDurationMs = verifyDurationMs,
        StartedAt = startedAt,
        EndedAt = endedAt,
        WorktreePath = worktreePath
    };

    private static Approval NewReviewApproval(
        Run run,
        TaskItem task,
        DateTimeOffset createdAt,
        ReviewVerdict verdict,
        string summary,
        ReviewFindingSeverity severity,
        string finding) => new()
    {
        Run = run,
        Kind = ReviewSchema.ReviewKind,
        Status = verdict == ReviewVerdict.Approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected,
        CreatedAt = createdAt,
        PayloadJson = ReviewJson.Serialize(new ReviewApprovalPayload
        {
            TaskId = task.Id,
            RunId = run.Id,
            Attempt = run.Attempt,
            Verdict = verdict,
            Summary = summary,
            Findings =
            [
                new ReviewFinding("src/Invoice.cs", 42, severity, finding)
            ],
            Feedback = "Reviewer feedback.",
            Reviewer = new ReviewReviewerInfo
            {
                RoleName = "Reviewer",
                AgentName = "reviewer",
                Model = "fake/fake-model",
                ReadOnly = true
            },
            CommitSha = run.CommitSha,
            BranchName = run.BranchName,
            Verify = new ReviewVerifyEvidence(
                run.VerifyCommand,
                run.VerifyExitCode,
                run.VerifyDurationMs,
                null,
                null),
            CreatedAt = createdAt
        })
    };
}

internal sealed record AutonomyReportScenario(
    Project Project,
    AutonomySchedule Schedule,
    AutonomySession Session,
    AutonomyProposal Proposal,
    TaskItem CompletedTask,
    Run CompletedRun,
    TaskItem BlockedTask,
    Run BlockedRun);
