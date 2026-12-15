using System.Data.Common;
using System.Text.RegularExpressions;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Supervisor;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class DashboardServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task GetSnapshot_OrdersTheBoardByAscendingPriorityThenOldestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var project = TestData.NewProject($"dashboard-{Guid.NewGuid():N}");
        var low = TestData.NewTask(project, "low", priority: 3, createdAt: now.AddMinutes(-30));
        var highOld = TestData.NewTask(project, "high-old", priority: 1, createdAt: now.AddMinutes(-20));
        var highNew = TestData.NewTask(project, "high-new", priority: 1, createdAt: now.AddMinutes(-10));
        var middle = TestData.NewTask(project, "middle", priority: 2, createdAt: now.AddMinutes(-25));

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.AddRange(low, highOld, highNew, middle);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.Equal(
            ["high-old", "high-new", "middle", "low"],
            snapshot.Tasks.Select(task => task.Title).ToArray());
        Assert.Equal([1, 1, 2, 3], snapshot.Tasks.Select(task => task.Priority).ToArray());
        Assert.All(snapshot.Tasks, task => Assert.NotEqual(default, task.CreatedAt));
        Assert.All(snapshot.Tasks, task => Assert.Null(task.LatestRun));
    }

    [Fact]
    public async Task GetSnapshot_MapsAcceptanceCriteriaOntoTheTaskCard()
    {
        var project = TestData.NewProject($"dashboard-criteria-{Guid.NewGuid():N}");
        var task = TestData.NewTask(project, "searchable criteria");
        task.AcceptanceCriteria = "The endpoint returns 200 and search finds this sentence.";

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.TaskItems.Add(task);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = Assert.Single(snapshot.Tasks);
        Assert.Equal(
            "The endpoint returns 200 and search finds this sentence.",
            card.AcceptanceCriteria);
    }

    [Fact]
    public async Task GetSnapshot_ProjectsTheLatestReviewVerdictAndHumanDecisionOnTheTaskCard()
    {
        var graph = await SeedGraphAsync();
        var now = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Succeeded,
            Attempt = 1,
            CommitSha = "abcdef0123456789abcdef0123456789abcdef01",
            BranchName = "atrium/dashboard-review",
            WorktreePath = "/tmp/atrium-worktrees/dashboard-review",
            DiffStat = "reviewed.txt | 1 +",
            StartedAt = now.AddMinutes(-5),
            EndedAt = now
        };
        var reviewPayload = new ReviewApprovalPayload
        {
            TaskId = graph.Task.Id,
            RunId = run.Id,
            Verdict = ReviewVerdict.Reject,
            Summary = "The test is missing.",
            Feedback = "Add the test.",
            Reviewer = new ReviewReviewerInfo { RoleName = "Reviewer", AgentName = "reviewer" },
            CommitSha = run.CommitSha,
            CreatedAt = now
        };
        var decisionPayload = new ReviewDecisionPayload
        {
            TaskId = graph.Task.Id,
            RunId = run.Id,
            Decision = ReviewDecisionKind.Reject,
            Actor = "human",
            Feedback = "Add the test.",
            ReviewerVerdict = ReviewVerdict.Reject,
            ReviewerSummary = "The test is missing.",
            DecidedAt = now.AddMinutes(1)
        };

        await using (var db = Database.CreateDbContext())
        {
            graph.Task.Status = WorkItemStatus.Review;
            db.Runs.Add(run);
            db.Approvals.AddRange(
                new Approval
                {
                    RunId = run.Id,
                    Kind = ReviewSchema.ReviewKind,
                    PayloadJson = ReviewJson.Serialize(reviewPayload),
                    Status = ApprovalStatus.Rejected,
                    CreatedAt = now,
                    DecidedAt = now
                },
                new Approval
                {
                    RunId = run.Id,
                    Kind = ReviewSchema.DecisionKind,
                    PayloadJson = ReviewJson.Serialize(decisionPayload),
                    Status = ApprovalStatus.Rejected,
                    CreatedAt = now.AddMinutes(1),
                    DecidedAt = now.AddMinutes(1)
                });
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var task = Assert.Single(snapshot.Tasks);
        Assert.NotNull(task.LatestRun);
        Assert.NotNull(task.LatestRun!.Review);
        Assert.Equal(ReviewVerdict.Reject, task.LatestRun.Review!.Verdict);
        Assert.Equal("The test is missing.", task.LatestRun.Review.Summary);
        Assert.NotNull(task.LatestRun.Decision);
        Assert.Equal(ReviewDecisionKind.Reject, task.LatestRun.Decision!.Decision);
        Assert.Equal("human", task.LatestRun.Decision.Actor);
        Assert.Equal("Add the test.", task.LatestRun.Decision.Feedback);
    }

    [Fact]
    public async Task GetSnapshot_MapsTheGoalChildCountAndTheParentTitle()
    {
        var graph = await SeedGraphAsync();
        var parentId = graph.Task.Id;

        await using (var db = Database.CreateDbContext())
        {
            var child = new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "Delegated child",
                Description = "test",
                AcceptanceCriteria = "test",
                Status = WorkItemStatus.Done,
                Priority = 3,
                CreatedAt = DateTimeOffset.UtcNow,
                AvailableAt = DateTimeOffset.UtcNow,
                ParentTaskId = parentId
            };
            db.TaskItems.Add(child);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var goal = snapshot.Tasks.Single(task => task.Id == parentId);
        Assert.Equal(1, goal.ChildTaskCount);
        Assert.Equal(1, goal.ChildTasksDone);
        Assert.Null(goal.ParentTaskId);

        var childCard = snapshot.Tasks.Single(task => task.Title == "Delegated child");
        Assert.Equal(parentId, childCard.ParentTaskId);
        Assert.Equal(graph.Task.Title, childCard.ParentTitle);
        Assert.Equal(0, childCard.ChildTaskCount);
    }

    [Fact]
    public async Task GetSnapshot_CountsOnlyRunningChildrenForTheCollapsedGoalBadge()
    {
        var graph = await SeedGraphAsync();
        var parentId = graph.Task.Id;
        var now = DateTimeOffset.UtcNow;

        await using (var db = Database.CreateDbContext())
        {
            db.TaskItems.AddRange(
                NewChild(graph, parentId, "Running child", WorkItemStatus.Running, now),
                NewChild(graph, parentId, "Done child", WorkItemStatus.Done, now),
                NewChild(graph, parentId, "Cancelled child", WorkItemStatus.Cancelled, now),
                new TaskItem
                {
                    ProjectId = graph.Project.Id,
                    Title = "Other goal",
                    Description = "test",
                    AcceptanceCriteria = "test",
                    Status = WorkItemStatus.Ready,
                    Priority = 1,
                    CreatedAt = now,
                    AvailableAt = now
                });
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var goal = snapshot.Tasks.Single(task => task.Id == parentId);
        Assert.Equal(1, goal.ChildTasksRunning);
        Assert.Equal(2, goal.ChildTaskCount);
        Assert.Equal(1, goal.ChildTasksDone);

        // A goal without running children, and a goal without children, both stay at zero.
        var otherGoal = snapshot.Tasks.Single(task => task.Title == "Other goal");
        Assert.Equal(0, otherGoal.ChildTasksRunning);
        Assert.Equal(0, otherGoal.ChildTaskCount);
    }

    [Fact]
    public async Task GetSnapshot_ProjectsTheBlockedStopReasonAndDetailOnTheTaskCard()
    {
        var graph = await SeedGraphAsync();

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Blocked;
            task.StopReason = TaskStopReason.MaxAttempts;
            task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.";
            task.RetryGuidance = "Reuse the existing empty-state helper.";
            task.RetryGuidanceActor = "human";
            task.RetryGuidancePending = true;
            task.RetryGuidanceUpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
            task.Attempts = 4;
            task.AgentAttempts = 3;
            task.MaxAttempts = 3;
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = Assert.Single(snapshot.Tasks);
        Assert.Equal(WorkItemStatus.Blocked, card.Status);
        Assert.Equal(TaskStopReason.MaxAttempts, card.StopReason);
        Assert.Equal(
            "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.",
            card.StopDetail);
        Assert.Equal("Reuse the existing empty-state helper.", card.RetryGuidance);
        Assert.Equal("human", card.RetryGuidanceActor);
        Assert.True(card.RetryGuidancePending);
        Assert.NotNull(card.RetryGuidanceUpdatedAt);
        Assert.Null(card.RetryGuidanceAppliedAt);
        // The card exposes the normal agent budget separately from the monotonic claim sequence.
        Assert.Equal(4, card.Attempts);
        Assert.Equal(3, card.AgentAttempts);
        Assert.Equal(3, card.MaxAttempts);
    }

    [Fact]
    public async Task GetSnapshot_ProjectAgentInfraAndTotalRunCountersSeparatelyWithoutMutatingTheRow()
    {
        var graph = await SeedGraphAsync();

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Attempts = 15;
            task.AgentAttempts = 2;
            task.MaxAttempts = 5;
            task.InfrastructureAttempts = 3;
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = Assert.Single(snapshot.Tasks);
        Assert.Equal(15, card.Attempts);
        Assert.Equal(2, card.AgentAttempts);
        Assert.Equal(5, card.MaxAttempts);
        Assert.Equal(3, card.InfrastructureAttempts);

        var detail = await new TaskQueryService(Database.CreateFactory()).GetAsync(graph.Task.Id);
        Assert.Equal(15, detail.Attempts);
        Assert.Equal(2, detail.AgentAttempts);
        Assert.Equal(5, detail.MaxAttempts);
        Assert.Equal(3, detail.InfrastructureAttempts);

        // A read model projects the counters; display/read logic never rewrites the persisted row.
        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.TaskItems.AsNoTracking()
                .SingleAsync(candidate => candidate.Id == graph.Task.Id);
            Assert.Equal(15, stored.Attempts);
            Assert.Equal(2, stored.AgentAttempts);
            Assert.Equal(5, stored.MaxAttempts);
            Assert.Equal(3, stored.InfrastructureAttempts);
        }
    }

    [Fact]
    public async Task GetSnapshot_ProjectsTheLastPlatformSyncResultOntoTheBoard()
    {
        var project = TestData.NewProject($"dashboard-sync-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var at = new DateTimeOffset(2026, 12, 9, 0, 30, 0, TimeSpan.Zero);
        var report = new ProjectSyncReport(
            project.Id,
            null,
            ProjectSyncState.Published,
            "Pushed 'chore/auto-sync-202612090030' and opened its auto-sync pull request.",
            at,
            Branch: "chore/auto-sync-202612090030",
            CommitSha: "1111111111111111111111111111111111111111",
            PullRequestUrl: "https://example.test/pr/30");
        var store = new ProjectSyncStateStore();
        store.Record(report);

        var snapshot = await CreateService(syncState: store).GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.Same(report, snapshot.ProjectSync);
    }

    [Fact]
    public async Task GetSnapshot_ReloadsTheDurableSyncBatchStateAfterARestart()
    {
        var project = TestData.NewProject($"dashboard-sync-durable-{Guid.NewGuid():N}");
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var oldest = now.AddMinutes(-8);
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.ProjectSyncStates.Add(new ProjectSyncStateRecord
            {
                ProjectId = project.Id,
                State = ProjectSyncState.Batching,
                Message = "Rapid batch is waiting.",
                OccurredAt = now,
                PublishPolicy = PublishPolicy.Rapid,
                PendingCommitCount = 2,
                OldestPendingCommitAt = oldest,
                WaitingReason = "Rapid batch is waiting: 2/5 unpublished commit(s).",
                NextTriggerAt = oldest.AddMinutes(60),
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var store = new ProjectSyncStateStore();
        var snapshot = await CreateService(syncState: store).GetSnapshotAsync(project.Id);

        Assert.NotNull(snapshot?.ProjectSync);
        Assert.Equal(ProjectSyncState.Batching, snapshot!.ProjectSync!.State);
        Assert.Equal(PublishPolicy.Rapid, snapshot.ProjectSync.PublishPolicy);
        Assert.Equal(2, snapshot.ProjectSync.PendingCommitCount);
        Assert.Equal(oldest, snapshot.ProjectSync.OldestPendingCommitAt);
        Assert.NotNull(store.Get(project.Id));
    }

    [Fact]
    public async Task GetSnapshot_ForAMachineRead_ProjectsNoManageOrReviewCapability()
    {
        var project = TestData.NewProject($"dashboard-machine-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService(access: AccessFor(null, isMachine: true))
            .GetSnapshotAsync(project.Id);

        Assert.NotNull(snapshot);
        Assert.Equal(project.Id, snapshot.ProjectId);
        Assert.False(snapshot.CanManage);
        Assert.False(snapshot.CanReview);
        Assert.False(snapshot.CanSubmitTask);
    }

    [Fact]
    public async Task GetSnapshot_ForAHumanAdminAndReviewer_KeepsTheManageAndReviewProjection()
    {
        var project = TestData.NewProject($"dashboard-human-{Guid.NewGuid():N}");
        var admin = new Account
        {
            DisplayName = "Admin",
            Email = "dashboard-admin@example.test",
            NormalizedEmail = "dashboard-admin@example.test",
            PasswordHash = "not-a-real-hash",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = AccountRole.Admin,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var reviewer = new Account
        {
            DisplayName = "Reviewer",
            Email = "dashboard-reviewer@example.test",
            NormalizedEmail = "dashboard-reviewer@example.test",
            PasswordHash = "not-a-real-hash",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            Role = AccountRole.User,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.Accounts.AddRange(admin, reviewer);
            db.ProjectMemberships.Add(new ProjectMembership
            {
                ProjectId = project.Id,
                AccountId = reviewer.Id,
                CanReview = true
            });
            await db.SaveChangesAsync();
        }

        var adminSnapshot = await CreateService(access: AccessFor(admin.Id))
            .GetSnapshotAsync(project.Id);
        Assert.NotNull(adminSnapshot);
        Assert.True(adminSnapshot.CanManage);
        Assert.True(adminSnapshot.CanReview);

        var reviewerSnapshot = await CreateService(access: AccessFor(reviewer.Id))
            .GetSnapshotAsync(project.Id);
        Assert.NotNull(reviewerSnapshot);
        Assert.False(reviewerSnapshot.CanManage);
        Assert.True(reviewerSnapshot.CanReview);
    }

    [Fact]
    public async Task GetSnapshot_WithoutAProject_ReturnsNullInsteadOfAnInventedBoard()
    {
        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.Null(snapshot);
    }

    [Fact]
    public async Task GetSnapshot_WhenTheDatabaseIsUnreachable_ThrowsInsteadOfReturningDemoData()
    {
        var service = new DashboardService(
            new ThrowingDbContextFactory(new InvalidOperationException("connection refused")),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetSnapshotAsync());

        // A failed read is a failure. The page owns the last-good-snapshot policy.
        Assert.Equal("connection refused", error.Message);
    }

    [Fact]
    public async Task GetSnapshot_WhenTheReadIsCancelled_PropagatesTheCancellation()
    {
        var cancellationToken = new CancellationToken(canceled: true);
        var service = new DashboardService(
            new ThrowingDbContextFactory(new OperationCanceledException(cancellationToken)),
            new OfflineOpenCodeClient(),
            new SupervisorState(TimeProvider.System));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetSnapshotAsync(cancellationToken));
    }

    [Fact]
    public async Task GetSnapshot_SelectsTheNewestRunPerTaskInSqlAndBreaksTiesOnId()
    {
        var startedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();

        // The last two runs share a StartedAt. Their ids share a prefix and differ only in the
        // final byte, where .NET and Postgres agree on the descending order.
        var lowerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var higherId = Guid.Parse("11111111-1111-1111-1111-222222222222");

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;

            for (var attempt = 1; attempt <= 40; attempt++)
            {
                db.Runs.Add(new Run
                {
                    TaskId = task.Id,
                    AgentInstanceId = graph.Agent.Id,
                    Status = RunStatus.Succeeded,
                    Attempt = attempt,
                    StartedAt = startedAt.AddMinutes(-attempt),
                    EndedAt = startedAt.AddMinutes(-attempt).AddSeconds(30),
                    VerifyExitCode = 0
                });
            }

            db.Runs.Add(new Run
            {
                Id = lowerId,
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 41,
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(1),
                VerifyExitCode = 0
            });

            db.Runs.Add(new Run
            {
                Id = higherId,
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 42,
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(2),
                VerifyExitCode = 1,
                FailureReason = "VerifyFailed"
            });

            await db.SaveChangesAsync();
        }

        var interceptor = new SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<AtriumDbContext>()
            .UseNpgsql(Fixture.ConnectionString)
            .AddInterceptors(interceptor)
            .Options;

        var snapshot = await CreateService(new SqlCapturingDbContextFactory(options)).GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = snapshot.Tasks.Single(task => task.Id == graph.Task.Id);
        Assert.NotNull(card.LatestRun);
        Assert.Equal(higherId, card.LatestRun!.Id);
        Assert.Equal(42, card.LatestRun.Attempt);
        Assert.Equal(RunStatus.Failed, card.LatestRun.Status);
        Assert.Equal("VerifyFailed", card.LatestRun.FailureReason);

        // The newest run is chosen by SQL, not by shipping the 42 runs to the app and filtering
        // in memory: exactly one command reads Runs and it keeps row 1 per task.
        var runCommand = Assert.Single(
            interceptor.Commands,
            sql => sql.Contains("\"Runs\"", StringComparison.Ordinal));

        // The provider resolves the newest run per task with a window function in SQL. The app
        // receives one run row per task instead of the whole project history.
        Assert.Matches(
            new Regex("ROW_NUMBER\\(\\) OVER\\(PARTITION BY [a-z0-9]+\\.\"TaskId\" ORDER BY [a-z0-9]+\\.\"StartedAt\" DESC, [a-z0-9]+\\.\"Id\" DESC\\)"),
            runCommand);
        Assert.Matches(new Regex("WHERE [a-z0-9]+\\.row <= 1"), runCommand);
        Assert.Contains("\"ProjectId\" = @project_Id", runCommand);

        // Nine bounded reads per refresh: the project list, the selected project, its agents, its
        // tasks with the newest run, the grouped child counts, its teams, its team roles, the
        // retained temporary-agent counts and the durable project sync state row. No read is
        // issued per team and no command returns more than one run row per task.
        Assert.Equal(9, interceptor.Commands.Count);
        Assert.DoesNotContain("SELECT r.*", runCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT r.*", runCommand, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetSnapshot_ProjectsTheNewestRunPerTaskAndLeavesTasksWithoutARunEmpty()
    {
        var startedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
        var graph = await SeedGraphAsync();
        Guid latestRunId;

        await using (var db = Database.CreateDbContext())
        {
            var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
            task.Status = WorkItemStatus.Review;

            db.TaskItems.Add(new TaskItem
            {
                ProjectId = graph.Project.Id,
                RoleId = graph.Role.Id,
                Title = "never-ran",
                Description = "no run",
                AcceptanceCriteria = "no run",
                Status = WorkItemStatus.Ready,
                CreatedAt = startedAt
            });

            var newest = new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Failed,
                Attempt = 2,
                StartedAt = startedAt.AddMinutes(20),
                EndedAt = startedAt.AddMinutes(25),
                FailureReason = "VerifyFailed",
                VerifyExitCode = 1,
                CommitSha = "0123456789abcdef0123456789abcdef01234567",
                BranchName = "atrium/latest-run",
                CostUsd = 0.75m
            };

            db.Runs.Add(newest);
            await db.SaveChangesAsync();
            latestRunId = newest.Id;

            // The older run is inserted after the newer one, so insertion order cannot decide
            // which run the board considers latest.
            db.Runs.Add(new Run
            {
                TaskId = task.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Succeeded,
                Attempt = 1,
                StartedAt = startedAt,
                EndedAt = startedAt.AddMinutes(5),
                VerifyExitCode = 0,
                CommitSha = "older-sha",
                BranchName = "atrium/older-run",
                CostUsd = 0.10m
            });
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = snapshot.Tasks.Single(task => task.Id == graph.Task.Id);
        Assert.NotNull(card.LatestRun);
        Assert.Equal(latestRunId, card.LatestRun!.Id);
        Assert.Equal(RunStatus.Failed, card.LatestRun.Status);
        Assert.Equal(2, card.LatestRun.Attempt);
        Assert.Equal("VerifyFailed", card.LatestRun.FailureReason);
        Assert.Equal(1, card.LatestRun.VerifyExitCode);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", card.LatestRun.CommitSha);
        Assert.Equal("atrium/latest-run", card.LatestRun.BranchName);
        Assert.Equal(0.75m, card.LatestRun.CostUsd);
        Assert.Equal(startedAt.AddMinutes(25), card.LatestRun.EndedAt);
        Assert.Equal("Test Agent", card.AgentName);
        Assert.Equal("TA", card.AgentInitials);
        Assert.Equal("#ffffff", card.AgentColor);

        var withoutRun = snapshot.Tasks.Single(task => task.Title == "never-ran");
        Assert.Null(withoutRun.LatestRun);
        Assert.Null(withoutRun.AgentName);
        Assert.Null(withoutRun.AgentInitials);
        Assert.Null(withoutRun.AgentColor);
    }

    private static TaskItem NewChild(
        TaskGraph graph,
        Guid parentId,
        string title,
        WorkItemStatus status,
        DateTimeOffset createdAt) => new()
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = title,
            Description = "test",
            AcceptanceCriteria = "test",
            Status = status,
            Priority = 3,
            CreatedAt = createdAt,
            AvailableAt = createdAt,
            ParentTaskId = parentId
        };

    [Fact]
    public async Task GetSnapshot_ExposesTheDesignKindAndStudyLinkOnTheBoardCard()
    {
        var project = TestData.NewProject($"dashboard-design-{Guid.NewGuid():N}");
        var designTask = TestData.NewTask(
            project,
            "Compact board study",
            status: WorkItemStatus.Backlog);
        designTask.Kind = TaskKind.DesignStudy;
        var study = new DesignStudy
        {
            ProjectId = project.Id,
            Task = designTask,
            Title = "Compact board study",
            Brief = "A denser board built from the real components.",
            Status = DesignStudyStatus.Draft
        };

        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            db.DesignStudies.Add(study);
            await db.SaveChangesAsync();
        }

        var snapshot = await CreateService().GetSnapshotAsync();

        Assert.NotNull(snapshot);
        var card = Assert.Single(snapshot.Tasks);
        Assert.Equal(TaskKind.DesignStudy, card.Kind);
        Assert.True(card.IsDesignTask);
        Assert.False(card.IsFromDesign);
        Assert.Equal(study.Id, card.DesignStudyId);
        Assert.Equal("Compact board study", card.DesignStudyTitle);
        Assert.Equal(DesignStudyStatus.Draft, card.DesignStudyStatus);
    }

    private DashboardService CreateService(
        IDbContextFactory<AtriumDbContext>? factory = null,
        IOpenCodeClient? client = null,
        IOpenCodeLiveState? liveState = null,
        IWorkerOpenCodeLiveService? workerLive = null,
        ProjectSyncStateStore? syncState = null,
        IProjectAccess? access = null) => new(
        factory ?? Database.CreateFactory(),
        client ?? new OfflineOpenCodeClient(),
        new SupervisorState(TimeProvider.System),
        liveState,
        workerLive,
        access: access,
        syncState: syncState);

    private ProjectAccessService AccessFor(Guid? accountId, bool isMachine = false) =>
        new(Database.CreateFactory(), new FixedCurrentAccount(accountId, isMachine));

    private sealed class FixedCurrentAccount(Guid? accountId, bool isMachine) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, isMachine));
    }

    [Fact]
    public async Task GetSnapshot_DerivesSessionCountFromTheLiveProjectionWithTheApiCountAsFallback()
    {
        var project = TestData.NewProject($"dashboard-live-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var liveState = new OpenCodeLiveState();
        liveState.Apply(
            new OpenCodeLiveEvent(
                OpenCodeLiveSignal.SessionCreated,
                SessionId: "ses_live",
                Title: "Live session",
                Directory: "/srv/repo"),
            DateTimeOffset.UtcNow);

        var withLive = new DashboardService(
            Database.CreateFactory(),
            new OnlineOpenCodeClient(3),
            new SupervisorState(TimeProvider.System),
            liveState);
        var liveSnapshot = await withLive.GetSnapshotAsync();

        Assert.NotNull(liveSnapshot);
        Assert.Equal(1, liveSnapshot.SessionCount);
        var session = Assert.Single(liveSnapshot.LiveSessions!);
        Assert.Equal("ses_live", session.SessionId);
        Assert.Equal("Live session", session.Title);

        var fallback = new DashboardService(
            Database.CreateFactory(),
            new OnlineOpenCodeClient(3),
            new SupervisorState(TimeProvider.System),
            new OpenCodeLiveState());
        var fallbackSnapshot = await fallback.GetSnapshotAsync();

        Assert.NotNull(fallbackSnapshot);
        Assert.Equal(3, fallbackSnapshot.SessionCount);
        Assert.Empty(fallbackSnapshot.LiveSessions!);
    }

    [Fact]
    public async Task GetSnapshot_WithAnActiveWorkerRun_UsesTheWorkerLiveSessionsAndNeverTheAppOpenCode()
    {
        var (_, worker, _) = await SeedActiveRunAsync("erik-pc");
        var at = DateTimeOffset.UtcNow;
        var workerSession = new OpenCodeLiveSession(
            "ses_worker",
            "Fix the stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: at,
            Connected: false,
            CostUsd: 0.12m,
            InputTokens: 800,
            OutputTokens: 90,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", at)],
            EventCount: 3);
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                requests[0].WorkerId,
                requests[0].WorkerName,
                new WorkerOpenCodeLive(
                    true,
                    "1.4.2",
                    "OpenCode API reachable",
                    [workerSession],
                    at),
                Reachable: true)
        ]);

        // The app's own server is reachable and even has an active session. It must not appear.
        var local = new CountingOpenCodeClient(4);
        var localLive = new OpenCodeLiveState();
        localLive.Apply(
            new OpenCodeLiveEvent(
                OpenCodeLiveSignal.SessionCreated,
                SessionId: "ses_app",
                Title: "App container session"),
            at);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                local,
                liveState: localLive,
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.True(snapshot.OpenCode.IsOnline);
        Assert.Equal(worker.Id, snapshot.OpenCodeWorkerId);
        Assert.Equal("erik-pc", snapshot.OpenCodeWorkerName);
        Assert.Contains("erik-pc", snapshot.OpenCode.Message);
        Assert.True(snapshot.OpenCodeStreamConnected);
        Assert.Equal(1, snapshot.SessionCount);
        var session = Assert.Single(snapshot.LiveSessions!);
        Assert.Equal("ses_worker", session.SessionId);
        Assert.True(session.Connected);
        Assert.Equal("bash", session.CurrentTool);
        Assert.Equal(at, snapshot.OpenCodeWorkerFetchedAt);
        Assert.False(snapshot.OpenCodeWorkerStale);
        Assert.DoesNotContain(snapshot.LiveSessions!, candidate => candidate.SessionId == "ses_app");
        Assert.Equal(0, local.HealthCalls);
        Assert.Equal(0, local.SessionCalls);
    }

    [Fact]
    public async Task GetSnapshot_WhenTheWorkerReadIsStale_MarksTheCardAndKeepsTheLastSeenTime()
    {
        await SeedActiveRunAsync("erik-pc");
        var fetchedAt = DateTimeOffset.UtcNow.AddSeconds(-9);
        var session = new OpenCodeLiveSession(
            "ses_stale",
            "Still running",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: fetchedAt,
            Connected: false,
            CostUsd: 0.1m,
            InputTokens: 10,
            OutputTokens: 5,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", fetchedAt)],
            EventCount: 2);
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                requests[0].WorkerId,
                requests[0].WorkerName,
                new WorkerOpenCodeLive(true, "1.4.2", "OpenCode API reachable", [session], fetchedAt),
                Reachable: true,
                Stale: true)
        ]);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                new CountingOpenCodeClient(0),
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.True(snapshot.OpenCodeStreamConnected);
        Assert.True(snapshot.OpenCodeWorkerStale);
        Assert.Equal(fetchedAt, snapshot.OpenCodeWorkerFetchedAt);
        Assert.Equal("ses_stale", Assert.Single(snapshot.LiveSessions!).SessionId);
    }

    [Fact]
    public async Task GetSnapshot_WhenTheWorkerProbeIsDelayed_ShowsDelayedInsteadOfOffline()
    {
        await SeedActiveRunAsync("erik-pc");
        var at = DateTimeOffset.UtcNow;
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                requests[0].WorkerId,
                requests[0].WorkerName,
                WorkerOpenCodeLive.Offline(
                    "Worker 'erik-pc' OpenCode has not answered the live probe within 20 s.",
                    at),
                Reachable: true,
                Delayed: true)
        ]);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                new CountingOpenCodeClient(0),
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.True(snapshot.OpenCodeProbeDelayed);
        Assert.False(snapshot.OpenCode.IsOnline);
        Assert.Contains("has not answered the live probe", snapshot.OpenCode.Message);
        Assert.Contains("erik-pc", snapshot.OpenCode.Message);
        Assert.False(snapshot.OpenCode.Message.Contains("unreachable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetSnapshot_WithTwoActiveWorkers_ShowsTheStaleWorkersOwnLastSeenTime()
    {
        var (staleWorker, freshWorker) = await SeedTwoActiveWorkerRunsAsync("erik-pc", "atlas-2");
        var staleFetchedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        var freshFetchedAt = DateTimeOffset.UtcNow.AddSeconds(-8);

        // The stale read is newer than the fresh read on the clock: its bridge call answered late.
        // Picking the minimum across workers would pair the fresh worker's timestamp with the
        // stale flag; the card must show the read it is actually refreshing.
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                staleWorker.Id,
                staleWorker.Name,
                new WorkerOpenCodeLive(
                    true,
                    "1.4.2",
                    "OpenCode API reachable",
                    [WorkerSession("ses_stale_worker", staleFetchedAt)],
                    staleFetchedAt),
                Reachable: true,
                Stale: true),
            new WorkerLiveResult(
                freshWorker.Id,
                freshWorker.Name,
                new WorkerOpenCodeLive(
                    true,
                    "1.4.2",
                    "OpenCode API reachable",
                    [WorkerSession("ses_fresh_worker", freshFetchedAt)],
                    freshFetchedAt),
                Reachable: true)
        ]);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                new CountingOpenCodeClient(0),
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.True(snapshot.OpenCodeWorkerStale);
        Assert.Equal(staleFetchedAt, snapshot.OpenCodeWorkerFetchedAt);
        Assert.Equal("erik-pc, atlas-2", snapshot.OpenCodeWorkerName);
        Assert.Null(snapshot.OpenCodeWorkerId);
        Assert.Equal(2, snapshot.SessionCount);
        Assert.Equal(
            ["ses_stale_worker", "ses_fresh_worker"],
            snapshot.LiveSessions!.Select(session => session.SessionId).ToArray());
        Assert.All(snapshot.LiveSessions!, session => Assert.True(session.Connected));
    }

    private static OpenCodeLiveSession WorkerSession(string sessionId, DateTimeOffset at) =>
        new(
            sessionId,
            "Fix the live stream",
            @"D:\dev\AgentAtrium",
            "running",
            "bash",
            "running",
            WaitingForApproval: false,
            IsReasoning: false,
            LastEventAt: at,
            Connected: false,
            CostUsd: 0.1m,
            InputTokens: 10,
            OutputTokens: 5,
            Tools: [new OpenCodeLiveTool("bash", "running", "call_bash", at)],
            EventCount: 2);

    [Fact]
    public async Task GetSnapshot_WithAnActiveWorkerRunAndNoWorkerSession_IsAnHonestEmptyState()
    {
        await SeedActiveRunAsync("erik-pc");
        var at = DateTimeOffset.UtcNow;
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                requests[0].WorkerId,
                requests[0].WorkerName,
                new WorkerOpenCodeLive(true, "1.4.2", "OpenCode API reachable", [], at),
                Reachable: true)
        ]);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                new CountingOpenCodeClient(5),
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.True(snapshot.OpenCode.IsOnline);
        Assert.True(snapshot.OpenCodeStreamConnected);
        Assert.Equal(0, snapshot.SessionCount);
        Assert.Empty(snapshot.LiveSessions!);
        Assert.Contains("no session is active", snapshot.OpenCode.Message);
    }

    [Fact]
    public async Task GetSnapshot_WhenTheWorkerIsUnreachable_DoesNotFallBackToTheAppOpenCodeServer()
    {
        var (_, worker, _) = await SeedActiveRunAsync("erik-pc");
        var at = DateTimeOffset.UtcNow;
        var workerLive = new FixedWorkerLiveService(requests =>
        [
            new WorkerLiveResult(
                requests[0].WorkerId,
                requests[0].WorkerName,
                WorkerOpenCodeLive.Offline(
                    "Worker 'erik-pc' OpenCode is unreachable: the worker did not answer.",
                    at),
                Reachable: false)
        ]);

        var local = new CountingOpenCodeClient(4);
        var localLive = new OpenCodeLiveState();
        localLive.Apply(
            new OpenCodeLiveEvent(
                OpenCodeLiveSignal.SessionCreated,
                SessionId: "ses_app",
                Title: "App container session"),
            at);

        var snapshot = await CreateService(
                Database.CreateFactory(),
                local,
                liveState: localLive,
                workerLive: workerLive)
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.Equal(worker.Id, snapshot.OpenCodeWorkerId);
        Assert.Equal("erik-pc", snapshot.OpenCodeWorkerName);
        Assert.False(snapshot.OpenCode.IsOnline);
        Assert.False(snapshot.OpenCodeStreamConnected);
        Assert.Equal(0, snapshot.SessionCount);
        Assert.Empty(snapshot.LiveSessions!);
        Assert.Contains("unreachable", snapshot.OpenCode.Message);
        Assert.Equal(0, local.HealthCalls);
        Assert.Equal(0, local.SessionCalls);
    }

    [Fact]
    public async Task GetSnapshot_WithAnActiveLocalRun_KeepsTheAppOpenCodeAsTheSource()
    {
        await SeedActiveLocalRunAsync();

        var local = new CountingOpenCodeClient(2);
        var snapshot = await CreateService(
                Database.CreateFactory(),
                local,
                workerLive: new UnusedWorkerLiveService())
            .GetSnapshotAsync();

        Assert.NotNull(snapshot);
        Assert.Null(snapshot.OpenCodeWorkerName);
        Assert.Equal(2, snapshot.SessionCount);
        Assert.True(local.HealthCalls > 0);
        Assert.True(local.SessionCalls > 0);
    }

    private async Task<(TaskGraph Graph, WorkerNode Worker, Run Run)> SeedActiveRunAsync(string workerName)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var worker = new WorkerNode
        {
            Name = workerName,
            TokenHash = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Workers.Add(worker);

        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        task.Status = WorkItemStatus.Running;

        var run = new Run
        {
            TaskId = task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorkerId = worker.Id,
            OpenCodeSessionId = "ses_worker",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();

        return (graph, worker, run);
    }

    private async Task<(WorkerNode Stale, WorkerNode Fresh)> SeedTwoActiveWorkerRunsAsync(
        string firstName,
        string secondName)
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var now = DateTimeOffset.UtcNow;

        var first = new WorkerNode
        {
            Name = firstName,
            TokenHash = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            LastSeenAt = now
        };
        var second = new WorkerNode
        {
            Name = secondName,
            TokenHash = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            LastSeenAt = now
        };
        db.Workers.AddRange(first, second);

        var firstTask = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        firstTask.Status = WorkItemStatus.Running;

        var secondTask = new TaskItem
        {
            ProjectId = graph.Project.Id,
            RoleId = graph.Role.Id,
            Title = "second worker task",
            Description = "test",
            AcceptanceCriteria = "test",
            Status = WorkItemStatus.Running,
            Priority = 3,
            CreatedAt = now,
            AvailableAt = now.AddMinutes(-1)
        };
        db.TaskItems.Add(secondTask);

        db.Runs.AddRange(
            new Run
            {
                TaskId = firstTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                WorkerId = first.Id,
                OpenCodeSessionId = "ses_stale_worker",
                StartedAt = now.AddMinutes(-1)
            },
            new Run
            {
                TaskId = secondTask.Id,
                AgentInstanceId = graph.Agent.Id,
                Status = RunStatus.Running,
                Attempt = 1,
                WorkerId = second.Id,
                OpenCodeSessionId = "ses_fresh_worker",
                StartedAt = now.AddMinutes(-1)
            });

        await db.SaveChangesAsync();
        return (first, second);
    }

    private async Task SeedActiveLocalRunAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);

        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        task.Status = WorkItemStatus.Running;

        db.Runs.Add(new Run
        {
            TaskId = task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Running,
            Attempt = 1,
            WorkerId = null,
            OpenCodeSessionId = "ses_local",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
    }

    private async Task<TaskGraph> SeedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        return await TestData.SeedTaskGraphAsync(db);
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

    private sealed class OnlineOpenCodeClient(int sessionCount) : IOpenCodeClient
    {
        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"));

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>(
                Enumerable.Range(1, sessionCount)
                    .Select(index => new OpenCodeSessionInfo($"ses_api_{index}", null, null, "running"))
                    .ToArray());

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class CountingOpenCodeClient(int sessionCount) : IOpenCodeClient
    {
        public int HealthCalls { get; private set; }
        public int SessionCalls { get; private set; }

        public Task<OpenCodeHealth> GetHealthAsync(CancellationToken cancellationToken = default)
        {
            HealthCalls++;
            return Task.FromResult(new OpenCodeHealth(true, "1.4.2", "OpenCode API reachable"));
        }

        public Task<IReadOnlyList<OpenCodeSessionInfo>> GetActiveSessionsAsync(
            CancellationToken cancellationToken = default)
        {
            SessionCalls++;
            return Task.FromResult<IReadOnlyList<OpenCodeSessionInfo>>(
                Enumerable.Range(1, sessionCount)
                    .Select(index => new OpenCodeSessionInfo($"ses_local_{index}", null, null, "running"))
                    .ToArray());
        }

        public Task<OpenCodeSessionTranscript> GetSessionTranscriptAsync(
            string sessionId,
            int maxMessages = OpenCodeTranscriptLimits.DefaultMaxMessages,
            CancellationToken cancellationToken = default) =>
            Task.FromException<OpenCodeSessionTranscript>(new OpenCodeSessionNotFoundException(sessionId));
    }

    private sealed class FixedWorkerLiveService(
        Func<IReadOnlyList<WorkerLiveRequest>, IReadOnlyList<WorkerLiveResult>> factory)
        : IWorkerOpenCodeLiveService
    {
        public Task<IReadOnlyList<WorkerLiveResult>> GetAsync(
            IReadOnlyList<WorkerLiveRequest> workers,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(factory(workers));
    }

    private sealed class UnusedWorkerLiveService : IWorkerOpenCodeLiveService
    {
        public Task<IReadOnlyList<WorkerLiveResult>> GetAsync(
            IReadOnlyList<WorkerLiveRequest> workers,
            CancellationToken cancellationToken = default) =>
            throw new Xunit.Sdk.XunitException(
                "The worker live service must not be queried without an active worker run.");
    }

    private sealed class ThrowingDbContextFactory(Exception exception) : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => throw exception;

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<AtriumDbContext>(exception);
    }

    private sealed class SqlCapturingDbContextFactory(DbContextOptions<AtriumDbContext> options)
        : IDbContextFactory<AtriumDbContext>
    {
        public AtriumDbContext CreateDbContext() => new(options);

        public Task<AtriumDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
