using System.Globalization;
using System.Net;
using System.Reflection;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Data.Queue;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Components.Pages;
using AgentAtrium.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Renders the run history pages and the board navigation from the Postgres fixture through
/// <see cref="HtmlRenderer"/>. The HTML is the assertion target: persisted task, status, exit
/// code, stderr and event order.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RunPageRenderingTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task RunHistory_RendersNewestFirstWithTaskAgentStatusAndFailure()
    {
        var now = new DateTimeOffset(2026, 3, 4, 10, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        Guid newerRunId;

        await using (var db = Database.CreateDbContext())
        {
            var olderTask = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            olderTask.Title = "Older persisted task";

            var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
            agent.DisplayName = "Milo";
            agent.Initials = "MI";
            agent.Color = "#67e8f9";

            var newerTask = new TaskItem
            {
                ProjectId = graph.Project.Id,
                Title = "Newest persisted task",
                Description = "newer",
                AcceptanceCriteria = "newer",
                Status = WorkItemStatus.Done,
                CreatedAt = now
            };

            db.TaskItems.Add(newerTask);
            await db.SaveChangesAsync();

            var newerRun = new Run
            {
                TaskId = newerTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 2,
                StartedAt = now.AddMinutes(-10),
                EndedAt = now.AddMinutes(-5),
                CostUsd = 1.12m,
                FailureReason = "VerifyFailed"
            };

            var olderRun = new Run
            {
                TaskId = olderTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = now.AddHours(-2),
                EndedAt = now.AddHours(-1),
                CostUsd = 0.61m
            };

            db.Runs.AddRange(newerRun, olderRun);
            await db.SaveChangesAsync();
            newerRunId = newerRun.Id;
        }

        var navigation = new RecordingNavigationManager();
        var html = await RenderAsync<RunHistory>(navigation);
        var rendered = WebUtility.HtmlDecode(html);

        foreach (var header in new[] { "Run", "Task", "Agent", "Attempt", "Status", "Started", "Ended", "Duration", "Cost", "Failure" })
        {
            Assert.Contains($">{header}</th>", html);
        }

        Assert.Contains("Newest persisted task", rendered);
        Assert.Contains("Read-only", rendered);
        Assert.Contains("Older persisted task", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("MI", rendered);
        Assert.Contains("#2", rendered);
        Assert.Contains("#1", rendered);
        Assert.Contains(FormatTimestamp(now.AddMinutes(-10)), rendered);
        Assert.Contains(FormatTimestamp(now.AddMinutes(-5)), rendered);
        Assert.Contains("Succeeded", rendered);
        Assert.Contains("Failed", rendered);
        Assert.Contains("5m 00s", rendered);
        Assert.Contains("1h 00m 00s", rendered);
        Assert.Contains("$1.12", rendered);
        Assert.Contains("$0.61", rendered);
        Assert.Contains("VerifyFailed", rendered);
        Assert.Contains("background-color:#67e8f9;width:24px;height:24px", html);
        Assert.Contains("bg-[#f87171]", html);
        Assert.Contains($"/runs/{newerRunId}", html);
        Assert.DoesNotContain("run.AgentInitials", html);
        Assert.DoesNotContain("run.AgentColor", html);
        Assert.True(
            html.IndexOf("Newest persisted task", StringComparison.Ordinal)
            < html.IndexOf("Older persisted task", StringComparison.Ordinal),
            "The newest run must render before the older run.");
    }

    [Fact]
    public async Task RunHistory_ProjectFilterLimitsRunsAndRendersTheArchivedHeader()
    {
        var first = await SeedGraphAsync();
        var second = await SeedGraphAsync();
        var archivedAt = new DateTimeOffset(2026, 5, 2, 9, 0, 0, TimeSpan.Zero);

        await using (var db = Database.CreateDbContext())
        {
            var firstTask = await db.TaskItems.SingleAsync(task => task.Id == first.Task.Id);
            firstTask.Title = "First project task";
            var secondTask = await db.TaskItems.SingleAsync(task => task.Id == second.Task.Id);
            secondTask.Title = "Second project task";

            db.Runs.AddRange(
                new Run
                {
                    TaskId = first.Task.Id,
                    AgentInstanceId = first.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = archivedAt.AddHours(-2),
                    EndedAt = archivedAt.AddHours(-1)
                },
                new Run
                {
                    TaskId = second.Task.Id,
                    AgentInstanceId = second.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = archivedAt.AddHours(-4),
                    EndedAt = archivedAt.AddHours(-3)
                });

            var project = await db.Projects.SingleAsync(candidate => candidate.Id == first.Project.Id);
            project.ArchivedAt = archivedAt;
            await db.SaveChangesAsync();
        }

        var html = await RenderAsync<RunHistory>(
            new RecordingNavigationManager($"http://localhost/runs?project={first.Project.Id}"));
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"runs-project-filter\"", html);
        Assert.Contains($"data-project-id=\"{first.Project.Id}\"", html);
        Assert.Contains($"aria-label=\"Run history for {first.Project.Name}\"", html);
        Assert.Contains("data-testid=\"runs-project-archived-badge\"", html);
        Assert.Contains("data-archived-at=", html);
        Assert.Contains("Archived", rendered);
        Assert.Contains("All runs", rendered);
        Assert.Contains("First project task", rendered);
        Assert.DoesNotContain("Second project task", rendered);

        var unknownId = Guid.NewGuid();
        var unknown = await RenderAsync<RunHistory>(
            new RecordingNavigationManager($"http://localhost/runs?project={unknownId}"));

        Assert.DoesNotContain("runs-project-filter", unknown);
        Assert.Contains("No runs recorded yet", unknown);
        Assert.DoesNotContain("First project task", unknown);
        Assert.DoesNotContain("Second project task", unknown);
    }

    [Fact]
    public async Task RunDetail_RendersTaskEvidenceExitCodeStderrAndEventOrder()
    {
        var startedAt = new DateTimeOffset(2026, 4, 5, 8, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Rendered detail task";
            task.Description = "Show the persisted run.";
            task.AcceptanceCriteria = "Exit code and stderr are visible.";

            var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
            agent.DisplayName = "Milo";
            agent.Initials = "MI";
            agent.Color = "#67e8f9";

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = agent.Id,
                OpenCodeSessionId = "ses_render_01",
                Status = RunStatus.Failed,
                Attempt = 2,
                WorktreePath = "/tmp/atrium-worktrees/render",
                BranchName = "atrium/task-render",
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                PromptText = "Implement the run detail page.",
                DiffStat = "2 files changed, 10 insertions(+), 3 deletions(-)",
                VerifyCommand = "dotnet test AgentAtrium.slnx",
                VerifyExitCode = 1,
                VerifyStdout = "passed 10, failed 1",
                VerifyStderr = "error: one test failed",
                VerifyDurationMs = 4321,
                FailureReason = "VerifyFailed",
                Feedback = "Fix the failing test and retry.",
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(12),
                CostUsd = 0.84m,
                Tokens = 18400,
                Summary = "The page renders but one verify test fails."
            };

            db.Runs.Add(run);
            db.RunEvents.AddRange(
                new RunEvent
                {
                    Run = run,
                    Type = "session.created",
                    PayloadJson = """{"agent":"programmer"}""",
                    CreatedAt = startedAt
                },
                new RunEvent
                {
                    Run = run,
                    Type = "tool.read",
                    PayloadJson = """{"path":"src/App.razor"}""",
                    CreatedAt = startedAt.AddMinutes(1)
                },
                new RunEvent
                {
                    Run = run,
                    Type = "verify.failed",
                    PayloadJson = """{"exit":1}""",
                    CreatedAt = startedAt.AddMinutes(2)
                });

            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var navigation = new RecordingNavigationManager();
        var html = await RenderAsync<RunDetailPage>(navigation, new Dictionary<string, object?>
        {
            ["Id"] = runId
        });

        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("Rendered detail task", rendered);
        Assert.Contains("Review gate", rendered);
        Assert.Contains("Show the persisted run.", rendered);
        Assert.Contains("Exit code and stderr are visible.", rendered);
        Assert.Contains("Milo", rendered);
        Assert.Contains("MI", rendered);
        Assert.Contains("background-color:#67e8f9;width:22px;height:22px", html);
        Assert.Contains("ses_render_01", rendered);
        Assert.Contains("Implement the run detail page.", rendered);
        Assert.Contains("The page renders but one verify test fails.", rendered);
        Assert.Contains("2 files changed, 10 insertions(+), 3 deletions(-)", rendered);
        Assert.Contains("0123456789abcdef0123456789abcdef01234567", rendered);
        Assert.Contains("atrium/task-render", rendered);
        Assert.Contains("/tmp/atrium-worktrees/render", rendered);
        Assert.Contains("dotnet test AgentAtrium.slnx", rendered);
        Assert.Contains("Exit 1", rendered);
        Assert.Contains("4321 ms", rendered);
        Assert.Contains("error: one test failed", rendered);
        Assert.Contains("VerifyFailed", rendered);
        Assert.Contains("Fix the failing test and retry.", rendered);
        Assert.Contains("The reviewer verdict and the human decision are persisted above.", rendered);
        Assert.Contains("No verdict", rendered);
        Assert.Contains(">Diff stat</h2>", html);
        Assert.Contains("bg-[#f87171]", html);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
        Assert.DoesNotContain("_detail.AgentInitials", html);
        Assert.DoesNotContain("_detail.AgentColor", html);

        var sessionCreated = rendered.IndexOf("session.created", StringComparison.Ordinal);
        var toolRead = rendered.IndexOf("tool.read", StringComparison.Ordinal);
        var verifyFailed = rendered.IndexOf("verify.failed", StringComparison.Ordinal);

        Assert.True(sessionCreated >= 0 && toolRead > sessionCreated && verifyFailed > toolRead,
            "Timeline events must render in (CreatedAt, Id) order.");
    }

    [Fact]
    public async Task RunDetail_WithABudgetExhaustedFailure_ExplainsTheStop()
    {
        var startedAt = new DateTimeOffset(2026, 4, 5, 9, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Budget-stopped task";

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_budget_stop",
                Status = RunStatus.Failed,
                Attempt = 1,
                FailureReason = RunFailureReason.BudgetExhausted.ToString(),
                Feedback = "The task budget of $1.00 is exhausted: $1.00 spent by terminal runs.",
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(3),
                CostUsd = 1.00m
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = runId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("BudgetExhausted", rendered);
        Assert.Contains("data-testid=\"run-budget-stop\"", html);
        Assert.Contains("Budget stop", rendered);
        Assert.Contains("interrupted once", rendered);
        Assert.Contains("not", rendered);
        Assert.Contains("retried", rendered);
        Assert.Contains("The task budget of $1.00 is exhausted", rendered);

        // The budget-stop explanation is catalog copy, so the Czech run detail has no English body.
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        string czech;
        try
        {
            var cs = System.Globalization.CultureInfo.GetCultureInfo("cs");
            System.Globalization.CultureInfo.CurrentCulture = cs;
            System.Globalization.CultureInfo.CurrentUICulture = cs;
            czech = WebUtility.HtmlDecode(await RenderAsync<RunDetailPage>(
                new RecordingNavigationManager(),
                new Dictionary<string, object?> { ["Id"] = runId }));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }

        Assert.Contains("Zastaveno rozpočtem", czech);
        Assert.Contains("narazil na limit rozpočtu úkolu, projektu nebo dne", czech);
        Assert.DoesNotContain("This run reached a task, project or daily budget limit", czech);
    }

    [Fact]
    public async Task RunDetail_RendersReviewerVerdictFindingsAndTheApproveRejectControls()
    {
        var graph = await SeedGraphAsync();
        var now = new DateTimeOffset(2026, 5, 6, 10, 0, 0, TimeSpan.Zero);
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Reviewable task";
            task.Description = "A change waits for the human decision.";
            task.AcceptanceCriteria = "The reviewer evidence and the controls are visible.";
            task.Status = WorkItemStatus.Review;

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = "/tmp/atrium-worktrees/reviewable",
                BranchName = "atrium/reviewable",
                CommitSha = "abcdef0123456789abcdef0123456789abcdef01",
                DiffStat = "reviewed-change.txt | 1 +",
                VerifyCommand = "dotnet test AgentAtrium.slnx",
                VerifyExitCode = 0,
                VerifyStdout = "Passed!",
                StartedAt = now.AddMinutes(-5),
                EndedAt = now,
                CostUsd = 0.12m,
                Tokens = 1234,
                Summary = "The change is ready for review."
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();

            var reviewPayload = new ReviewApprovalPayload
            {
                TaskId = task.Id,
                RunId = run.Id,
                Attempt = 1,
                Verdict = ReviewVerdict.Approve,
                Summary = "The regression test is present.",
                Findings =
                [
                    new ReviewFinding(
                        "src/AgentAtrium.Web/Program.cs",
                        42,
                        ReviewFindingSeverity.Major,
                        "Add a test for the rejected retry prompt."),
                    new ReviewFinding(
                        "docs/TESTING.md",
                        null,
                        ReviewFindingSeverity.Minor,
                        "Record the new test in the inventory.")
                ],
                Feedback = "Add the regression test and re-run verify.",
                Reviewer = new ReviewReviewerInfo
                {
                    RoleName = "Reviewer",
                    AgentName = "reviewer",
                    Model = "fake/fake-model",
                    SessionId = "ses_review_render",
                    Directory = "/tmp/atrium-worktrees/reviewable",
                    ReadOnly = true
                },
                CommitSha = run.CommitSha,
                BranchName = run.BranchName,
                WorktreePath = run.WorktreePath,
                DiffStat = run.DiffStat,
                Verify = new ReviewVerifyEvidence(run.VerifyCommand, 0, 12, "Passed!", string.Empty),
                CreatedAt = now,
                CostUsd = 0.01m,
                Tokens = 200
            };

            db.Approvals.Add(new Approval
            {
                RunId = run.Id,
                Kind = ReviewSchema.ReviewKind,
                PayloadJson = ReviewJson.Serialize(reviewPayload),
                Status = ApprovalStatus.Approved,
                CreatedAt = now,
                DecidedAt = now
            });
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = runId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("Reviewable task", rendered);
        Assert.Contains("reviewer approved", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("The regression test is present.", rendered);
        Assert.Contains("Add the regression test and re-run verify.", rendered);
        Assert.Contains("Add a test for the rejected retry prompt.", rendered);
        Assert.Contains("src/AgentAtrium.Web/Program.cs:42", rendered);
        Assert.Contains("docs/TESTING.md", rendered);
        Assert.Contains("major", rendered);
        Assert.Contains("minor", rendered);
        Assert.Contains("data-can-decide=\"true\"", html);
        Assert.Contains("Approve and merge", rendered);
        Assert.Contains("Reject", rendered);
        Assert.Contains("data-testid=\"review-approve\"", html);
        Assert.Contains("data-testid=\"review-reject\"", html);
        Assert.Contains("data-testid=\"review-feedback\"", html);
        Assert.Contains("merge into dev", rendered);
        Assert.Contains("never auto-merges main or master", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-testid=\"review-verdict\"", html);
        Assert.Contains("data-testid=\"review-finding\"", html);
        Assert.DoesNotContain("run.CommitSha", html);
    }

    [Fact]
    public async Task RunDetail_WithAHumanDecision_RendersThePersistedMergeAndNoControls()
    {
        var graph = await SeedGraphAsync();
        var now = new DateTimeOffset(2026, 5, 7, 11, 0, 0, TimeSpan.Zero);
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Approved task";
            task.Status = WorkItemStatus.Done;
            task.CompletedAt = now;

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                WorktreePath = "/tmp/atrium-worktrees/approved",
                BranchName = "atrium/approved",
                CommitSha = "1234567890abcdef1234567890abcdef12345678",
                DiffStat = "reviewed-change.txt | 1 +",
                VerifyExitCode = 0,
                StartedAt = now.AddMinutes(-5),
                EndedAt = now,
                CostUsd = 0.12m,
                Tokens = 1234
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();

            var reviewPayload = new ReviewApprovalPayload
            {
                TaskId = task.Id,
                RunId = run.Id,
                Verdict = ReviewVerdict.Approve,
                Summary = "The change meets the criteria.",
                Feedback = "Ship it.",
                Reviewer = new ReviewReviewerInfo
                {
                    RoleName = "Reviewer",
                    AgentName = "reviewer",
                    SessionId = "ses_review_approved",
                    ReadOnly = true
                },
                CommitSha = run.CommitSha,
                CreatedAt = now.AddMinutes(-2)
            };

            var decisionPayload = new ReviewDecisionPayload
            {
                TaskId = task.Id,
                RunId = run.Id,
                Decision = ReviewDecisionKind.Approve,
                Actor = "human",
                ReviewerVerdict = ReviewVerdict.Approve,
                ReviewerSummary = "The change meets the criteria.",
                ReviewerApprovalId = null,
                CommitSha = run.CommitSha,
                BranchName = run.BranchName,
                WorktreePath = run.WorktreePath,
                DefaultBranch = "dev",
                Merged = true,
                MergeCommitSha = "fedcba9876543210fedcba9876543210fedcba98",
                WorktreePruned = true,
                BranchDeleted = true,
                DecidedAt = now
            };

            db.Approvals.AddRange(
                new Approval
                {
                    RunId = run.Id,
                    Kind = ReviewSchema.ReviewKind,
                    PayloadJson = ReviewJson.Serialize(reviewPayload),
                    Status = ApprovalStatus.Approved,
                    CreatedAt = now.AddMinutes(-2),
                    DecidedAt = now.AddMinutes(-2)
                },
                new Approval
                {
                    RunId = run.Id,
                    Kind = ReviewSchema.DecisionKind,
                    PayloadJson = ReviewJson.Serialize(decisionPayload),
                    Status = ApprovalStatus.Approved,
                    CreatedAt = now,
                    DecidedAt = now
                });
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var html = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = runId });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("approved by human", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-testid=\"review-decision\"", html);
        Assert.Contains("data-can-decide=\"false\"", html);
        Assert.Contains("worktree pruned", rendered);
        Assert.Contains("branch deleted", rendered);
        Assert.Contains("merged dev", rendered);
        Assert.Contains("fedcba9", rendered);
        Assert.DoesNotContain("Approve and merge", rendered);
        Assert.DoesNotContain("data-testid=\"review-approve\"", html);
        Assert.DoesNotContain("data-testid=\"review-reject\"", html);
    }

    [Fact]
    public async Task RunHistory_WithAReviewVerdict_RendersTheReviewColumnBadge()
    {
        var graph = await SeedGraphAsync();
        var now = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "History review task";
            task.Status = WorkItemStatus.Review;

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                CommitSha = "abcdef0123456789abcdef0123456789abcdef01",
                BranchName = "atrium/history-review",
                WorktreePath = "/tmp/atrium-worktrees/history-review",
                StartedAt = now.AddMinutes(-5),
                EndedAt = now
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();

            db.Approvals.Add(new Approval
            {
                RunId = run.Id,
                Kind = ReviewSchema.ReviewKind,
                PayloadJson = ReviewJson.Serialize(new ReviewApprovalPayload
                {
                    TaskId = task.Id,
                    RunId = run.Id,
                    Verdict = ReviewVerdict.Reject,
                    Summary = "The test is missing.",
                    Feedback = "Add the test.",
                    Reviewer = new ReviewReviewerInfo { RoleName = "Reviewer", AgentName = "reviewer" },
                    CommitSha = run.CommitSha,
                    CreatedAt = now
                }),
                Status = ApprovalStatus.Rejected,
                CreatedAt = now,
                DecidedAt = now
            });
            await db.SaveChangesAsync();
        }

        var html = await RenderAsync<RunHistory>(new RecordingNavigationManager());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains(">Review</th>", html);
        Assert.Contains("History review task", rendered);
        Assert.Contains("data-testid=\"history-review-verdict\"", html);
        Assert.Contains("data-review=\"Reject\"", html);
        Assert.Contains("reviewer rejected", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunHistory_WithAProjectQuery_ListsOnlyThatProjectsRuns()
    {
        var graph = await SeedGraphAsync();
        var now = new DateTimeOffset(2026, 8, 2, 9, 0, 0, TimeSpan.Zero);

        await using (var db = Database.CreateDbContext())
        {
            var ownTask = await db.TaskItems.SingleAsync(task => task.Id == graph.Task.Id);
            ownTask.Title = "Own project run";

            var otherProject = new Project
            {
                Name = $"other-project-{Guid.NewGuid():N}",
                RepoPath = "/tmp/agentatrium-other",
                DefaultBranch = "dev",
                CreatedAt = now
            };
            var otherTask = new TaskItem
            {
                Project = otherProject,
                RoleId = graph.Role.Id,
                Title = "Other project run",
                Description = "other",
                AcceptanceCriteria = "other",
                Status = WorkItemStatus.Ready
            };

            db.Runs.AddRange(
                new Run
                {
                    TaskId = ownTask.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = now.AddMinutes(-5),
                    EndedAt = now
                },
                new Run
                {
                    Task = otherTask,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = 1,
                    StartedAt = now.AddMinutes(-4),
                    EndedAt = now
                });
            await db.SaveChangesAsync();
        }

        var filtered = await RenderAsync<RunHistory>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Project"] = graph.Project.Id });
        var all = await RenderAsync<RunHistory>(new RecordingNavigationManager());

        var filteredText = WebUtility.HtmlDecode(filtered);
        Assert.Contains("Own project run", filteredText);
        Assert.DoesNotContain("Other project run", filteredText);

        var allText = WebUtility.HtmlDecode(all);
        Assert.Contains("Own project run", allText);
        Assert.Contains("Other project run", allText);
    }

    [Fact]
    public async Task RunDetail_WithBlankOptionalFields_RendersTheMissingMarkerAndNeutralFailureTone()
    {
        var graph = await SeedGraphAsync();
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Blank optional fields";

            var run = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "   ",
                Status = RunStatus.Running,
                StartedAt = new DateTimeOffset(2026, 5, 6, 7, 0, 0, TimeSpan.Zero),
                FailureReason = "   "
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var navigation = new RecordingNavigationManager();
        var html = await RenderAsync<RunDetailPage>(navigation, new Dictionary<string, object?>
        {
            ["Id"] = runId
        });
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("Blank optional fields", rendered);
        Assert.Contains("session —", rendered);
        Assert.Contains("No run events recorded.", rendered);
        Assert.DoesNotContain("text-red-200/90", html);
    }

    [Fact]
    public async Task RunDetail_WithAnUnknownId_NavigatesToTheNotFoundRoute()
    {
        var navigation = new RecordingNavigationManager();

        var html = await RenderAsync<RunDetailPage>(navigation, new Dictionary<string, object?>
        {
            ["Id"] = Guid.NewGuid()
        });

        // The prerendered HTTP response is a 302 to /not-found (verified manually); this component
        // test asserts the navigation decision itself. The fallback panel is a safety net and is
        // not the production output, so it is not asserted here.
        Assert.Contains(navigation.Navigations, uri => uri.EndsWith("/not-found", StringComparison.Ordinal));
        Assert.DoesNotContain("Verify evidence", html);
        Assert.DoesNotContain("Status timeline", html);
    }

    [Fact]
    public async Task RunsHeader_KeepsBoardOfficeAndRunsVisibleOnBothRunPages()
    {
        var graph = await SeedGraphAsync();
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = new DateTimeOffset(2026, 6, 7, 9, 0, 0, TimeSpan.Zero),
                EndedAt = new DateTimeOffset(2026, 6, 7, 9, 5, 0, TimeSpan.Zero)
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var listHtml = await RenderAsync<RunHistory>(new RecordingNavigationManager());
        var detailHtml = await RenderAsync<RunDetailPage>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["Id"] = runId });

        foreach (var html in new[] { listHtml, detailHtml })
        {
            var navStart = html.IndexOf("data-testid=\"app-nav\"", StringComparison.Ordinal);
            Assert.True(navStart >= 0, "The run page must render the shared app navigation.");
            var navEnd = html.IndexOf("</nav>", navStart, StringComparison.Ordinal);
            Assert.True(navEnd > navStart);
            var nav = html[navStart..navEnd];

            Assert.Contains("data-testid=\"nav-board\"", nav);
            Assert.Contains("data-testid=\"nav-office\"", nav);
            Assert.Contains("data-testid=\"nav-designs\"", nav);
            Assert.Contains("data-testid=\"nav-audits\"", nav);
            Assert.Contains("data-testid=\"nav-metrics\"", nav);
            Assert.Contains("href=\"/office\"", nav);
            Assert.Contains(">Office</a>", nav);
            // Runs and Knowledge are in the account menu, not the primary navigation.
            Assert.DoesNotContain("data-testid=\"nav-runs\"", nav);
            Assert.DoesNotContain("data-testid=\"nav-knowledge\"", nav);
            Assert.DoesNotContain("data-testid=\"theme-toggle\"", nav);
            Assert.DoesNotContain("data-testid=\"language-switcher\"", nav);
            Assert.DoesNotContain("hidden", nav);
        }
    }

    [Fact]
    public async Task BoardHeader_LinksToTheRunsHistoryAndRendersPersistedAvatars()
    {
        await SeedGraphAsync();
        var navigation = new RecordingNavigationManager();

        var html = await RenderAsync<Home>(navigation);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"nav-board\"", html);
        Assert.Contains("data-testid=\"nav-office\"", html);
        Assert.Contains("data-testid=\"nav-designs\"", html);
        Assert.Contains("data-testid=\"nav-audits\"", html);
        Assert.Contains("data-testid=\"nav-metrics\"", html);
        Assert.DoesNotContain("data-testid=\"nav-runs\"", html);
        Assert.DoesNotContain("data-testid=\"nav-knowledge\"", html);
        Assert.DoesNotContain("Runs</button>", html);
        Assert.DoesNotContain("data-testid=\"app-github\"", html);
        Assert.DoesNotContain("data-testid=\"boost-button-header\"", html);
        Assert.DoesNotContain("data-testid=\"run-audit-button\"", html);
        Assert.DoesNotContain("data-testid=\"app-header-actions\"", html);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", html);
        Assert.Contains("data-testid=\"autonomy-open\"", html);
        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", html);
        Assert.Contains("data-testid=\"hire-button-sidebar\"", html);
        Assert.Contains("Hire agent", rendered);
        Assert.DoesNotContain("Loop controls need a persisted project", rendered);

        Assert.Contains("data-testid=\"agent-look\"", html);
        Assert.Contains("data-look=\"sprout\"", html);
        Assert.Contains("background-color:#ffffff;width:44px;height:44px", html);
        Assert.Contains(">TA<", rendered);
        Assert.DoesNotContain("teamAgent.Initials", html);
        Assert.DoesNotContain("teamAgent.Color", html);
        Assert.DoesNotContain("selectedAgent.Initials", html);
        Assert.DoesNotContain("selectedAgent.Color", html);
    }

    [Fact]
    public async Task Home_BoardAndOffice_ExposeTheNarrowPanelTriggerAndSupervisorModalAndKeepTheDesktopPanel()
    {
        await SeedGraphAsync();

        var board = await RenderAsync<Home>(new RecordingNavigationManager());

        Assert.DoesNotContain("data-testid=\"loop-drawer\"", board);
        Assert.Contains("data-testid=\"project-panel-toggle\"", board);
        Assert.Contains("aria-controls=\"project-panel\"", board);
        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", board);
        Assert.Contains("data-testid=\"supervisor-modal-root\"", board);
        Assert.Contains("hidden h-full w-[320px] shrink-0 flex-col overflow-hidden border-r border-[#334155] bg-[#0f172a]/70 lg:flex", board);
        Assert.Contains("data-testid=\"project-panel\"", board);
        Assert.DoesNotContain("data-testid=\"loop-panel\"", board);
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", board);

        var office = await RenderAsync<Home>(
            new RecordingNavigationManager(),
            new Dictionary<string, object?> { ["InitialView"] = "office" });

        Assert.Contains("data-testid=\"office\"", office);
        Assert.Contains("data-testid=\"project-panel-toggle\"", office);
        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", office);
        Assert.Contains("data-testid=\"project-panel\"", office);
        Assert.DoesNotContain("data-testid=\"loop-drawer\"", office);
        Assert.DoesNotContain("data-testid=\"loop-panel\"", office);
        Assert.DoesNotContain("data-testid=\"office-sidebar-panel\"", office);
    }

    [Fact]
    public async Task Home_WithoutAProject_ShowsAnEmptyBoardAndNoDemoData()
    {
        var navigation = new RecordingNavigationManager();

        var html = await RenderAsync<Home>(navigation);
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("No project is persisted yet.", rendered);
        Assert.Contains("data-live=\"unknown\"", html);
        Assert.Contains("No snapshot yet", rendered);
        Assert.Contains("never substitutes demo data", rendered);
        Assert.DoesNotContain("Demo data", rendered);
        Assert.DoesNotContain("Aria", rendered);
        Assert.DoesNotContain("href=\"/runs\"", html);
    }

    [Fact]
    public async Task Home_RendersTheSupervisorModalTriggerForThePersistedProject()
    {
        var graph = await SeedGraphAsync();

        var html = await RenderAsync<Home>(new RecordingNavigationManager());
        var rendered = WebUtility.HtmlDecode(html);

        Assert.Contains("data-testid=\"supervisor-modal-trigger\"", html);
        Assert.Contains("data-testid=\"supervisor-modal-root\"", html);
        Assert.DoesNotContain("data-testid=\"supervisor-modal\"", html);
        Assert.DoesNotContain("data-testid=\"loop-panel\"", html);
        Assert.Contains("data-testid=\"boost-button-sidebar\"", html);
        Assert.Contains("data-testid=\"autonomy-open\"", html);
        Assert.Contains("Temporary boost", rendered);
        Assert.Contains(graph.Project.Name, rendered);
        Assert.DoesNotContain("href=\"/settings\"", html);
        Assert.DoesNotContain("data-testid=\"nav-settings\"", html);
        Assert.DoesNotContain("data-testid=\"nav-workers\"", html);
        Assert.DoesNotContain("data-testid=\"app-github\"", html);
    }

    [Fact]
    public void RunPages_DeclareTheDocumentedRoutes()
    {
        var listRoute = typeof(RunHistory).GetCustomAttributes<RouteAttribute>().Single();
        var detailRoute = typeof(RunDetailPage).GetCustomAttributes<RouteAttribute>().Single();
        var officeRoute = typeof(OfficePage).GetCustomAttributes<RouteAttribute>().Single();

        Assert.Equal("/runs", listRoute.Template);
        Assert.Equal("/runs/{Id:guid}", detailRoute.Template);
        Assert.Equal("/office", officeRoute.Template);
    }

    [Fact]
    public async Task RunHistory_WithoutRuns_RendersTheEmptyState()
    {
        var navigation = new RecordingNavigationManager();

        var html = await RenderAsync<RunHistory>(navigation);

        Assert.Contains("No runs recorded yet", html);
        Assert.Contains("The history is empty.", html);
        Assert.DoesNotContain("<tbody", html);
    }

    private async Task<string> RenderAsync<TComponent>(
        RecordingNavigationManager navigation,
        Dictionary<string, object?>? parameters = null)
        where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new TestWebHostEnvironment());
        services.AddRazorComponents();
        services.AddSingleton<IDbContextFactory<AtriumDbContext>>(Database.CreateFactory());
        services.AddSingleton<RunQueryService>();
        services.AddSingleton<IRunQueryService>(services => services.GetRequiredService<RunQueryService>());
        services.AddSingleton<IOpenCodeClient>(new OfflineOpenCodeClient());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(new SupervisorState(TimeProvider.System));
        services.AddSingleton(new SupervisorSignal(TimeProvider.System));
        services.AddSingleton(new SupervisorEvents(NullLogger<SupervisorEvents>.Instance));
        services.AddSingleton(new ProjectLoopStore(Database.CreateFactory(), TimeProvider.System));
        services.AddSingleton<ITaskQueue>(new DapperTaskQueue(Database.CreateFactory()));
        services.AddSingleton<LoopControlService>();
        services.AddSingleton<AgentAtrium.Web.Services.IAutonomySessionService, StubAutonomySessionService>();
        services.AddSingleton<AgentAtrium.Web.Services.IReviewService, StubReviewService>();
        services.AddSingleton<AgentAtrium.Web.Services.IProjectDirectory>(new EmptyProjectDirectory());
        services.AddSingleton<AgentAtrium.Web.Services.ITaskIntakeService>(new StubTaskIntakeService());
        services.AddSingleton<AgentAtrium.Web.Services.ITaskService>(new StubTaskService());
        services.AddSingleton<AgentAtrium.Web.Services.ITaskRetryService>(new StubTaskRetryService());
        services.AddSingleton<DashboardService>();
        services.AddSingleton<IDashboardService>(services => services.GetRequiredService<DashboardService>());
        services.AddSingleton<NavigationManager>(navigation);

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var view = ParameterView.FromDictionary(
                parameters ?? new Dictionary<string, object?>());
            var output = await renderer.RenderComponentAsync<TComponent>(view);
            return output.ToHtmlString();
        });
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager(string uri = "http://localhost/") => Initialize(uri, uri);

        public List<string> Navigations { get; } = [];

        protected override void NavigateToCore(string uri, bool forceLoad) => Navigations.Add(uri);
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AgentAtrium.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class OfflineOpenCodeClient : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(false, null, "offline"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>([]);

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }
}
