using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Runs;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Infrastructure.Evidence;
using AgentAtrium.Infrastructure.Git;
using AgentAtrium.Supervisor;
using AgentAtrium.Tests.Database;
using AgentAtrium.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// DS-05: a design task never starts the code reviewer. The gate returns Skipped before it creates
/// a session, so a design review cannot produce a code-review verdict or an automatic merge.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class DesignReviewGateTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task DS05_CodeReviewerIsSkippedForADesignTask()
    {
        using var repo = new ToyRepoFixture();
        var scenario = await ReviewScenarioFactory.SeedAsync(
            Database,
            repo,
            reviewerVerdict: ReviewVerdict.Approve);

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(row => row.Id == scenario.Task.Id);
            task.Kind = TaskKind.DesignStudy;
            await db.SaveChangesAsync();
        }

        var factory = Database.CreateFactory();
        var time = TimeProvider.System;
        var gate = new ReviewGate(
            factory,
            new ThrowingOpenCodeRunApi(),
            new GitWorktreeService(NullLogger<GitWorktreeService>.Instance),
            new RunEventStore(factory, time),
            new ReviewEvidenceStore(NullLogger<ReviewEvidenceStore>.Instance),
            new WorkerPathMapper(factory),
            Options.Create(new SupervisorOptions
            {
                ReviewTimeoutSeconds = 30,
                ReviewerRoleName = scenario.Reviewer.Name
            }),
            time,
            NullLogger<ReviewGate>.Instance);

        var result = await gate.ReviewAsync(RunOutcome.FromRun(scenario.Run), scenario.Task.Id);

        Assert.Equal(ReviewGateOutcome.Skipped, result.Outcome);

        await using var verify = Database.CreateDbContext();
        Assert.Equal(
            1,
            await verify.Approvals.CountAsync(row =>
                row.RunId == scenario.Run.Id && row.Kind == ReviewSchema.ReviewKind));
        Assert.Equal(
            WorkItemStatus.Review,
            (await verify.TaskItems.AsNoTracking().SingleAsync(row => row.Id == scenario.Task.Id)).Status);
        Assert.False(File.Exists(Path.Combine(repo.Path, ReviewScenarioFactory.ChangeFile)));
    }

    private sealed class ThrowingOpenCodeRunApi : IOpenCodeRunApi
    {
        private static InvalidOperationException NotExpected() =>
            new("A design task must never start a reviewer session.");

        public Task<OpenCodeCreatedSession> CreateSessionAsync(
            string directory,
            string title,
            OpenCodeSessionKind sessionKind = OpenCodeSessionKind.Run,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeCreatedSession>(NotExpected());

        public Task SetAgentAsync(
            string sessionId,
            string agent,
            OpenCodeModelRef? model,
            CancellationToken cancellationToken = default) =>
            Task.FromException(NotExpected());

        public Task PromptAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default) =>
            Task.FromException(NotExpected());

        public Task WaitAsync(
            string sessionId,
            DateTimeOffset deadline,
            CancellationToken cancellationToken = default) =>
            Task.FromException(NotExpected());

        public Task<OpenCodeMessages> GetMessagesAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeMessages>(NotExpected());

        public Task<OpenCodeStats> GetStatsAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeStats>(NotExpected());

        public Task<OpenCodeDiff> GetDiffAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeDiff>(NotExpected());

        public Task InterruptAsync(
            string sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromException(NotExpected());
    }
}
