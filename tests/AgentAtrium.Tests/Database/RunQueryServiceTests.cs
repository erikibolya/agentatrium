using System.Text.Json;
using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class RunQueryServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task List_ReturnsNewestFirstWithTaskAgentAttemptStatusDurationAndFailure()
    {
        var now = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        var otherGraph = await SeedGraphAsync();
        Guid olderRunId;
        Guid newerRunId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Older persisted task";

            var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
            agent.DisplayName = "Milo";
            agent.Initials = "MI";
            agent.Color = "#67e8f9";

            var olderRun = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = now.AddHours(-3),
                EndedAt = now.AddHours(-2.5),
                CostUsd = 0.61m,
                Summary = "Older run finished."
            };

            var newerRun = new Run
            {
                TaskId = otherGraph.Task.Id,
                AgentInstanceId = otherGraph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 2,
                StartedAt = now.AddHours(-1),
                EndedAt = now.AddMinutes(-30),
                CostUsd = 1.12m,
                FailureReason = "VerifyFailed"
            };

            db.Runs.AddRange(olderRun, newerRun);
            await db.SaveChangesAsync();

            olderRunId = olderRun.Id;
            newerRunId = newerRun.Id;
        }

        var service = new RunQueryService(Database.CreateFactory());

        var allRuns = await service.ListAsync(projectId: null);

        Assert.Equal([newerRunId, olderRunId], allRuns.Select(run => run.Id));
        Assert.Equal("VerifyFailed", allRuns[0].FailureReason);

        var older = allRuns[1];
        Assert.Equal("Older persisted task", older.TaskTitle);
        Assert.Equal("Milo", older.AgentName);
        Assert.Equal("MI", older.AgentInitials);
        Assert.Equal("#67e8f9", older.AgentColor);
        Assert.Equal(1, older.Attempt);
        Assert.Equal(RunStatus.Succeeded, older.Status);
        Assert.Equal(now.AddHours(-3), older.StartedAt);
        Assert.Equal(now.AddHours(-2.5), older.EndedAt);
        Assert.Equal(TimeSpan.FromMinutes(30), older.Duration);
        Assert.Equal(0.61m, older.CostUsd);
        Assert.Null(older.FailureReason);

        var newer = allRuns[0];
        Assert.Equal(otherGraph.Task.Title, newer.TaskTitle);
        Assert.Equal(2, newer.Attempt);
        Assert.Equal(RunStatus.Failed, newer.Status);
        Assert.Equal(TimeSpan.FromMinutes(30), newer.Duration);
        Assert.Equal(1.12m, newer.CostUsd);

        var projectRuns = await service.ListAsync(graph.Project.Id);
        Assert.Equal([olderRunId], projectRuns.Select(run => run.Id));
    }

    [Fact]
    public async Task Get_ReturnsEveryEvidenceFieldAndOrdersEventsByCreatedAtThenId()
    {
        var startedAt = new DateTimeOffset(2026, 2, 3, 9, 30, 0, TimeSpan.Zero);
        var eventTime = new DateTimeOffset(2026, 2, 3, 9, 35, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = "Runs detail task";
            task.Description = "Render the persisted run.";
            task.AcceptanceCriteria = "Exit code and stderr are visible.";

            var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
            agent.DisplayName = "Milo";
            agent.Initials = "MI";
            agent.Color = "#67e8f9";

            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_detail_01",
                Status = RunStatus.Failed,
                Attempt = 2,
                WorktreePath = "/tmp/atrium-worktrees/detail",
                BranchName = "atrium/task-detail",
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                PromptText = "Implement the run detail page.",
                UsageJson = """{"input":120,"output":30}""",
                DiffStat = "3 files changed, 42 insertions(+), 7 deletions(-)",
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
                    Id = EventId(4),
                    Run = run,
                    Type = "verify.failed",
                    PayloadJson = """{"exit":1}""",
                    CreatedAt = eventTime.AddMinutes(1)
                },
                new RunEvent
                {
                    Id = EventId(2),
                    Run = run,
                    Type = "tool.read",
                    PayloadJson = """{"path":"src/App.razor"}""",
                    CreatedAt = eventTime
                },
                new RunEvent
                {
                    Id = EventId(3),
                    Run = run,
                    Type = "tool.start",
                    PayloadJson = """{"tool":"bash"}""",
                    CreatedAt = eventTime.AddMinutes(-1)
                },
                new RunEvent
                {
                    Id = EventId(1),
                    Run = run,
                    Type = "session.created",
                    PayloadJson = """{"agent":"programmer"}""",
                    CreatedAt = eventTime
                });

            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var service = new RunQueryService(Database.CreateFactory());

        var detail = await service.GetAsync(runId);

        Assert.NotNull(detail);
        Assert.Equal("Runs detail task", detail.TaskTitle);
        Assert.Equal("Render the persisted run.", detail.TaskDescription);
        Assert.Equal("Exit code and stderr are visible.", detail.AcceptanceCriteria);
        Assert.Equal(graph.Project.Name, detail.ProjectName);
        Assert.Equal("Milo", detail.AgentName);
        Assert.Equal("MI", detail.AgentInitials);
        Assert.Equal("#67e8f9", detail.AgentColor);
        Assert.Equal(2, detail.Attempt);
        Assert.Equal(RunStatus.Failed, detail.Status);
        Assert.Equal("ses_detail_01", detail.OpenCodeSessionId);
        Assert.Equal("Implement the run detail page.", detail.PromptText);
        Assert.Equal("The page renders but one verify test fails.", detail.Summary);
        Assert.Equal("3 files changed, 42 insertions(+), 7 deletions(-)", detail.DiffStat);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", detail.CommitSha);
        Assert.Equal("/tmp/atrium-worktrees/detail", detail.WorktreePath);
        Assert.Equal("atrium/task-detail", detail.BranchName);
        Assert.Equal("dotnet test AgentAtrium.slnx", detail.VerifyCommand);
        Assert.Equal(1, detail.VerifyExitCode);
        Assert.Equal("passed 10, failed 1", detail.VerifyStdout);
        Assert.Equal("error: one test failed", detail.VerifyStderr);
        Assert.Equal(4321, detail.VerifyDurationMs);
        Assert.Equal("VerifyFailed", detail.FailureReason);
        Assert.Equal("Fix the failing test and retry.", detail.Feedback);
        Assert.Equal(startedAt, detail.StartedAt);
        Assert.Equal(startedAt.AddMinutes(12), detail.EndedAt);
        Assert.Equal(TimeSpan.FromMinutes(12), detail.Duration);
        Assert.Equal(0.84m, detail.CostUsd);
        Assert.Equal(18400, detail.Tokens);

        Assert.Equal(
            ["tool.start", "session.created", "tool.read", "verify.failed"],
            detail.Events.Select(runEvent => runEvent.Type));
        Assert.Equal(
            [EventId(3), EventId(1), EventId(2), EventId(4)],
            detail.Events.Select(runEvent => runEvent.Id));
        Assert.All(detail.Events, runEvent => Assert.NotEqual(default, runEvent.CreatedAt));
        using var payload = JsonDocument.Parse(detail.Events[^1].PayloadJson);
        Assert.Equal(1, payload.RootElement.GetProperty("exit").GetInt32());
    }

    [Fact]
    public async Task Get_ForAnUnknownRunId_ReturnsNull()
    {
        var service = new RunQueryService(Database.CreateFactory());

        var detail = await service.GetAsync(Guid.NewGuid());

        Assert.Null(detail);
    }

    [Fact]
    public async Task BlankTaskAndAgentFields_RenderAsTheMissingMarker()
    {
        var graph = await SeedGraphAsync();

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Title = " ";

            var agent = await db.Agents.SingleAsync(candidate => candidate.Id == graph.Agent.Id);
            agent.DisplayName = string.Empty;
            agent.Initials = string.Empty;
            agent.Color = string.Empty;

            db.Runs.Add(new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });

            await db.SaveChangesAsync();
        }

        var service = new RunQueryService(Database.CreateFactory());

        var item = Assert.Single(await service.ListAsync(projectId: null));
        Assert.Equal(RunDisplay.Missing, item.TaskTitle);
        Assert.Equal(RunDisplay.Missing, item.AgentName);
        Assert.Equal(RunDisplay.Missing, item.AgentInitials);
        Assert.Equal("#334155", item.AgentColor);
        Assert.Null(item.Duration);

        var detail = await service.GetAsync(item.Id);
        Assert.NotNull(detail);
        Assert.Equal(RunDisplay.Missing, detail.TaskTitle);
        Assert.Equal(RunDisplay.Missing, detail.AgentName);
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
    }

    private static Guid EventId(int value) =>
        Guid.Parse($"00000000-0000-0000-0000-{value:D12}");
}
