using System.Text.Json;
using AgentAtrium.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class RunEvidenceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task RunEvidenceFields_RoundTripThroughPostgres()
    {
        TaskGraph graph;
        Guid runId;

        await using (var db = Database.CreateDbContext())
        {
            graph = await TestData.SeedTaskGraphAsync(db);
            var run = new Run
            {
                TaskId = graph.Task.Id,
                AgentInstanceId = graph.Agent.Id,
                OpenCodeSessionId = "ses_evidence",
                Status = RunStatus.Failed,
                Attempt = 2,
                WorktreePath = "/tmp/atrium-worktrees/evidence",
                BranchName = "atrium/task-evidence",
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                PromptText = "line one\nline two",
                UsageJson = """{"input": 120, "output": 30}""",
                DiffStat = "2 files changed, 10 insertions(+), 3 deletions(-)",
                VerifyCommand = "dotnet test AgentAtrium.slnx",
                VerifyExitCode = 1,
                VerifyStdout = "passed 10, failed 1",
                VerifyStderr = "error: one test failed",
                VerifyDurationMs = 4321,
                FailureReason = "VerifyFailed",
                Feedback = "Fix the failing test and retry.",
                EndedAt = DateTimeOffset.UtcNow
            };

            db.Runs.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        await using var verify = Database.CreateDbContext();
        var stored = await verify.Runs.SingleAsync(run => run.Id == runId);

        Assert.Equal(RunStatus.Failed, stored.Status);
        Assert.Equal(2, stored.Attempt);
        Assert.Equal("/tmp/atrium-worktrees/evidence", stored.WorktreePath);
        Assert.Equal("atrium/task-evidence", stored.BranchName);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", stored.CommitSha);
        Assert.Equal("line one\nline two", stored.PromptText);
        Assert.Equal("2 files changed, 10 insertions(+), 3 deletions(-)", stored.DiffStat);
        Assert.Equal("dotnet test AgentAtrium.slnx", stored.VerifyCommand);
        Assert.Equal(1, stored.VerifyExitCode);
        Assert.Equal("passed 10, failed 1", stored.VerifyStdout);
        Assert.Equal("error: one test failed", stored.VerifyStderr);
        Assert.Equal(4321, stored.VerifyDurationMs);
        Assert.Equal("VerifyFailed", stored.FailureReason);
        Assert.Equal("Fix the failing test and retry.", stored.Feedback);

        Assert.NotNull(stored.UsageJson);
        using var usage = JsonDocument.Parse(stored.UsageJson);
        Assert.Equal(120, usage.RootElement.GetProperty("input").GetInt32());
        Assert.Equal(30, usage.RootElement.GetProperty("output").GetInt32());
    }
}
