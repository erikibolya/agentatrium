using System.Net;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.OpenCode;
using AgentAtrium.Core.Reviews;
using AgentAtrium.Core.Worktrees;
using AgentAtrium.Infrastructure.Data;
using AgentAtrium.Tests.Supervisor;
using AgentAtrium.Web.Models;
using AgentAtrium.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// The task-scoped remediation chat is a real persisted conversation. It must seed the requested
/// task only, redact secrets, preserve author/timestamp/scope, stay read-only, survive stop/new,
/// report expired sessions honestly and enforce project authorization.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class RemediationChatServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetOrCreate_SeedsTheTaskFailureRunDiffAndReviewerEvidenceOnlyForTheRequestedProject()
    {
        var graph = await SeedBlockedGraphAsync();
        var run = await AddRunAsync(graph, verifyStderr: "fatal: token=supersecret\nFailed! - Failed: 1, Passed: 10");
        await AddReviewAsync(run.Id, graph.Task.Id, summary: "The parser change is incomplete.", feedback: "Add the missing null check.");
        await AddEventAsync(run.Id, "verify.failed", "{\"exit\":1,\"token\":\"supersecret\"}", Now.AddMinutes(-4));
        await AddEventAsync(run.Id, "tool.read", "{\"path\":\"secret.txt\"}", Now.AddMinutes(-3));

        var other = await SeedBlockedGraphAsync();
        await AddRunAsync(other, verifyStderr: "other-project-secret-token");

        var explanationLookup = await new TaskFailureExplanationService(
            Database.CreateFactory(),
            new ManualTimeProvider(Now)).GetAsync(
                graph.Task.Id,
                graph.Project.Id,
                FailureViewer.LocalAdmin);
        Assert.Equal(FailureExplanationStatus.Found, explanationLookup.Status);
        Assert.Equal("review_rejected", explanationLookup.Explanation?.Cause);
        Assert.Contains("Add the missing null check", explanationLookup.Explanation?.Summary ?? string.Empty, StringComparison.Ordinal);

        var service = CreateService(out _);
        var lookup = await service.GetOrCreateAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);

        Assert.Equal(RemediationChatLookupStatus.Found, lookup.Status);
        var chat = Assert.IsType<RemediationChatView>(lookup.Chat);
        Assert.Equal(run.Id, chat.RunId);
        Assert.True(chat.HasRun);
        Assert.Equal(RemediationChatStatus.Active, chat.Status);

        var seed = Assert.IsType<RemediationChatMessageView>(chat.ContextMessage);
        Assert.Contains("Acceptance criteria", seed.Content, StringComparison.Ordinal);
        Assert.Contains(graph.Task.AcceptanceCriteria, seed.Content, StringComparison.Ordinal);
        Assert.Contains("The reviewer rejected the run", seed.Content, StringComparison.Ordinal);
        Assert.Contains("dotnet test AgentAtrium.slnx", seed.Content, StringComparison.Ordinal);
        Assert.Contains("2 files changed", seed.Content, StringComparison.Ordinal);
        Assert.Contains("Add the missing null check.", seed.Content, StringComparison.Ordinal);
        Assert.Contains("verify.failed", seed.Content, StringComparison.Ordinal);
        Assert.Contains("read-only remediation assistant", seed.Content, StringComparison.Ordinal);
        Assert.Contains("[redacted]", seed.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", seed.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("other-project-secret-token", seed.Content, StringComparison.Ordinal);

        // Opening the same task again reuses the conversation instead of seeding a second one.
        var again = await service.GetOrCreateAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.Equal(chat.Id, again.Chat?.Id);
        Assert.Single(again.Chat!.Messages);
    }

    [Fact]
    public async Task Send_PersistsHumanAndAgentMessagesWithAuthorsTimestampsAndTaskRunIds()
    {
        var graph = await SeedBlockedGraphAsync();
        var run = await AddRunAsync(graph);
        var service = CreateService(out var agent);
        agent.Answer = "Check src/Parser.cs:42 and add the null guard.";

        var chat = await GetChatAsync(service, graph);
        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "The test fails with token=supersecret. What should change?");

        Assert.True(result.Succeeded);
        var updated = Assert.IsType<RemediationChatView>(result.Chat);
        Assert.Equal(RemediationChatStatus.Active, updated.Status);

        var human = updated.Messages.Single(message =>
            message.Author == RemediationChatAuthor.Human);
        var answer = updated.Messages.Single(message =>
            message.Author == RemediationChatAuthor.Agent);

        Assert.Equal(RemediationChatMessageKind.Message, human.Kind);
        Assert.Equal(graph.Task.Id, human.TaskId);
        Assert.Equal(run.Id, human.RunId);
        Assert.Equal(Now, human.CreatedAt);
        Assert.Contains("[redacted]", human.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret", human.Content, StringComparison.Ordinal);

        Assert.Equal(agent.Answer, answer.Content);
        Assert.Equal(graph.Task.Id, answer.TaskId);
        Assert.Equal(run.Id, answer.RunId);
        Assert.Equal(Now, answer.CreatedAt);

        // The first prompt carries the seeded context plus the human message; only the read-only
        // chat seam was called.
        Assert.Single(agent.CreatedSessions);
        Assert.Equal(run.WorktreePath, agent.CreatedSessions[0].Directory);
        // The project's reviewer role is read-only by default; the chat selects that agent.
        Assert.Equal("test-agent", agent.CreatedSessions[0].AgentName);
        Assert.Contains("Acceptance criteria", agent.Prompts[0], StringComparison.Ordinal);
        Assert.Contains("The test fails", agent.Prompts[0], StringComparison.Ordinal);
        Assert.False(agent.Stopped);
    }

    [Fact]
    public async Task Send_WithAReviewerNameThatOnlyATeamRoleHas_NeverBorrowsTheTeamReviewer()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var teamReviewerAgentName = await SeedForeignTeamRoleAsync("Team Reviewer", "foreign-reviewer");

        // Legacy data can point the project reviewer at a name only another project's team role
        // carries. The chat must never select that team's read-only agent; with no shared role of
        // the name it falls back to the configured read-only agent.
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(row => row.Id == graph.Project.Id);
            project.ReviewerRoleName = "Team Reviewer";
            await db.SaveChangesAsync();
        }

        var service = CreateService(out var agent);
        var chat = await GetChatAsync(service, graph);
        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Agree on a fix before retrying.");

        Assert.True(result.Succeeded);
        var session = Assert.Single(agent.CreatedSessions);
        Assert.NotEqual(teamReviewerAgentName, session.AgentName);
        Assert.Equal(Options.Create(new RemediationChatOptions()).Value.AgentName, session.AgentName);
    }

    [Fact]
    public async Task Send_IsReadOnly_AndNeverChangesTheTaskOrAReachesARetrySeam()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var service = CreateService(out var agent);

        await using (var db = Database.CreateDbContext())
        {
            var before = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == graph.Task.Id);
            var beforeStatus = before.Status;
            var beforeStop = before.StopReason;
            var beforeDetail = before.StopDetail;
            var beforeDescription = before.Description;
            var beforeAcceptance = before.AcceptanceCriteria;
            var beforeAttempts = before.AgentAttempts;

            var chat = await GetChatAsync(service, graph);
            await service.SendAsync(
                chat.Id,
                graph.Project.Id,
                FailureViewer.LocalAdmin,
                "Propose a fix; do not change anything.");

            var after = await db.TaskItems.AsNoTracking().SingleAsync(task => task.Id == graph.Task.Id);
            Assert.Equal(beforeStatus, after.Status);
            Assert.Equal(beforeStop, after.StopReason);
            Assert.Equal(beforeDetail, after.StopDetail);
            Assert.Equal(beforeDescription, after.Description);
            Assert.Equal(beforeAcceptance, after.AcceptanceCriteria);
            Assert.Equal(beforeAttempts, after.AgentAttempts);
        }

        // The public surface has no retry or edit method: the only effects are conversation rows
        // and the read-only agent's own prompt/wait/read calls.
        var methods = typeof(IRemediationChatService)
            .GetMethods()
            .Select(method => method.Name)
            .ToArray();
        Assert.DoesNotContain("RetryBlockedAsync", methods);
        Assert.DoesNotContain("UpdateTask", methods);
        Assert.DoesNotContain("EditWorktree", methods);
        Assert.Contains("SendAsync", methods);
        Assert.Equal(1, agent.CreateCalls);
        Assert.Equal(1, agent.AskCalls);
    }

    [Fact]
    public async Task Send_WhenTheReadOnlyAgentChangesTheWorktree_DiscardsTheAnswerClosesAndNeverReusesTheSession()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("0123abc|clean"));
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("4567def|dirty"));
        var service = CreateService(out var agent, guard);
        var chat = await GetChatAsync(service, graph);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        Assert.True(result.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, result.Chat?.Status);
        Assert.Equal("read_only_violation", result.Chat?.LastErrorCode);
        Assert.Null(result.Chat?.OpenCodeSessionId);
        Assert.False(result.Chat?.CanSend);
        Assert.True(agent.Stopped);
        Assert.DoesNotContain(
            result.Chat!.Messages,
            message => message.Author == RemediationChatAuthor.Agent);
        Assert.Contains(
            result.Chat.Messages,
            message =>
                message.Kind == RemediationChatMessageKind.Notice &&
                message.Content.Contains("read-only", StringComparison.OrdinalIgnoreCase));

        // The compromised session is never prompted again: a second send on the same chat is
        // refused outright, even though a before/after comparison would now see the same dirty
        // worktree and accept the exchange.
        var second = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Try again in the same conversation.");

        Assert.False(second.Succeeded);
        Assert.Null(second.Chat);
        Assert.Contains("closed", second.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, agent.CreateCalls);
        Assert.Equal(1, agent.AskCalls);
        Assert.Single(agent.Prompts);

        // Starting over is an explicit new conversation with a fresh session, not a reuse.
        var reopened = await service.GetOrCreateAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.Equal(RemediationChatLookupStatus.Found, reopened.Status);
        Assert.NotEqual(chat.Id, reopened.Chat?.Id);
        Assert.Equal(RemediationChatStatus.Active, reopened.Chat?.Status);

        // The read-only violation never changes the blocked task or retries it.
        await using var db = Database.CreateDbContext();
        var task = await db.TaskItems.AsNoTracking().SingleAsync(candidate => candidate.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
        Assert.Equal(TaskStopReason.VerifyFailed, task.StopReason);
    }

    [Fact]
    public async Task Send_ForATaskWithoutARun_GuardsTheProjectCheckoutTheSessionRunsIn()
    {
        var graph = await SeedBlockedGraphAsync();
        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("0123abc|clean"));
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("4567def|dirty"));
        var service = CreateService(out var agent, guard);
        var chat = await GetChatAsync(service, graph);
        Assert.False(chat.HasRun);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        // The no-run chat creates its session in the project checkout, so that is the directory
        // the read-only guard must snapshot before and after the exchange. The project has no
        // default worker, so the guard stays on the app-local checkout.
        Assert.Equal(graph.Project.RepoPath, agent.CreatedSessions[0].Directory);
        Assert.Equal(2, guard.Calls);
        Assert.All(guard.Paths, path => Assert.Equal(graph.Project.RepoPath, path));
        Assert.All(guard.WorkerIds, workerId => Assert.Null(workerId));
        Assert.Equal(RemediationChatStatus.Closed, result.Chat?.Status);
        Assert.Equal("read_only_violation", result.Chat?.LastErrorCode);
        Assert.True(agent.Stopped);
    }

    [Fact]
    public async Task Send_WithAWorkerRun_GuardsTheWorkerCheckoutAndAcceptsACleanExchange()
    {
        var graph = await SeedBlockedGraphAsync();
        var worker = await AddWorkerAsync("guard-clean-worker");
        var run = await AddRunAsync(
            graph,
            workerId: worker.Id,
            worktreePath: @"C:\Workers\atrium\worktrees\blocked-parser");
        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("abc123|clean"));
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("abc123|clean"));
        var service = CreateService(out var agent, guard);
        var chat = await GetChatAsync(service, graph);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        // A clean worker checkout passes, and both snapshots name the same worker and path as the
        // chat session. Without the worker id the guard would inspect the app container instead.
        Assert.True(result.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, result.Chat?.Status);
        Assert.Contains(
            result.Chat!.Messages,
            message => message.Author == RemediationChatAuthor.Agent && message.Content == agent.Answer);
        Assert.Equal(2, guard.Calls);
        Assert.All(guard.Paths, path => Assert.Equal(run.WorktreePath, path));
        Assert.All(guard.WorkerIds, workerId => Assert.Equal(worker.Id, workerId));
        Assert.Equal(run.WorktreePath, agent.CreatedSessions[0].Directory);
    }

    [Fact]
    public async Task Send_WhenTheWorkerGuardCannotReadTheCheckoutBeforeThePrompt_ClosesWithoutAsking()
    {
        var graph = await SeedBlockedGraphAsync();
        var worker = await AddWorkerAsync("guard-before-worker");
        await AddRunAsync(
            graph,
            workerId: worker.Id,
            worktreePath: @"C:\Workers\atrium\worktrees\blocked-parser");
        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Failed(WorktreeFailureReason.WorkerUnavailable));
        var service = CreateService(out var agent, guard);
        var chat = await GetChatAsync(service, graph);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        // The guard cannot inspect the worker checkout, so the exchange must fail closed. It never
        // prompts the read-only agent in a checkout it cannot verify.
        Assert.True(result.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, result.Chat?.Status);
        Assert.Equal("guard_unavailable", result.Chat?.LastErrorCode);
        Assert.False(result.Chat!.CanSend);
        Assert.Null(result.Chat.OpenCodeSessionId);
        Assert.Equal(0, agent.CreateCalls);
        Assert.Equal(0, agent.AskCalls);
        Assert.DoesNotContain(
            result.Chat.Messages,
            message => message.Author == RemediationChatAuthor.Agent);
        Assert.Contains(
            result.Chat.Messages,
            message => message.Kind == RemediationChatMessageKind.Notice &&
                       message.Content.Contains("worker checkout", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Send_WhenTheWorkerGuardCannotReadTheCheckoutAfterTheAnswer_DiscardsItAndCloses()
    {
        var graph = await SeedBlockedGraphAsync();
        var worker = await AddWorkerAsync("guard-after-worker");
        await AddRunAsync(
            graph,
            workerId: worker.Id,
            worktreePath: @"C:\Workers\atrium\worktrees\blocked-parser");
        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("abc123|clean"));
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Failed(WorktreeFailureReason.Timeout));
        var service = CreateService(out var agent, guard);
        agent.Answer = "A fix that must never become retry guidance.";
        var chat = await GetChatAsync(service, graph);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        // The prompt ran, but the after snapshot could not be read. Two unusable snapshots must not
        // mean "no violation": the answer is discarded, the session is abandoned and the chat closes.
        Assert.True(result.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, result.Chat?.Status);
        Assert.Equal("guard_unavailable", result.Chat?.LastErrorCode);
        Assert.Null(result.Chat?.OpenCodeSessionId);
        Assert.DoesNotContain(
            result.Chat!.Messages,
            message => message.Author == RemediationChatAuthor.Agent);
        Assert.Contains(
            result.Chat.Messages,
            message => message.Kind == RemediationChatMessageKind.Notice &&
                       message.Content.Contains("worker checkout", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, agent.AskCalls);
        Assert.True(agent.Stopped);
    }

    [Fact]
    public async Task Send_ForAWorkerBackedProjectWithoutARun_UsesTheProjectDefaultWorker()
    {
        var graph = await SeedBlockedGraphAsync();
        var worker = await AddWorkerAsync("guard-project-worker");
        await using (var db = Database.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(candidate => candidate.Id == graph.Project.Id);
            project.DefaultWorkerId = worker.Id;
            await db.SaveChangesAsync();
        }

        var guard = new FakeWorktreeGuard();
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("abc123|clean"));
        guard.States.Enqueue(RemediationChatWorktreeSnapshot.Captured("abc123|clean"));
        var service = CreateService(out var agent, guard);
        var chat = await GetChatAsync(service, graph);
        Assert.False(chat.HasRun);

        var result = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Propose a fix.");

        // A no-run chat on a worker-backed project runs in the project checkout on that worker.
        Assert.True(result.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, result.Chat?.Status);
        Assert.Equal(graph.Project.RepoPath, agent.CreatedSessions[0].Directory);
        Assert.All(guard.WorkerIds, workerId => Assert.Equal(worker.Id, workerId));
        Assert.All(guard.Paths, path => Assert.Equal(graph.Project.RepoPath, path));
    }

    [Fact]
    public async Task Stop_DuringAnInFlightSend_IsNotUndoneByTheLateAnswer()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var service = CreateService(out var agent);
        agent.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = await GetChatAsync(service, graph);

        var send = service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Agree on a fix before retrying.");
        await agent.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopped = await service.StopAsync(chat.Id, graph.Project.Id, FailureViewer.LocalAdmin);
        Assert.True(stopped.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, stopped.Chat?.Status);
        Assert.True(agent.Stopped);

        agent.Answer = "Late answer that must not reopen the chat.";
        agent.Gate.TrySetResult();
        var late = await send.WaitAsync(TimeSpan.FromSeconds(5));

        // The late completion cannot overwrite the human's close or append its stale answer.
        Assert.True(late.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, late.Chat?.Status);
        Assert.DoesNotContain(
            late.Chat!.Messages,
            message => message.Author == RemediationChatAuthor.Agent);

        await using var db = Database.CreateDbContext();
        var row = await db.RemediationChats.AsNoTracking().SingleAsync(candidate => candidate.Id == chat.Id);
        Assert.Equal(RemediationChatStatus.Closed, row.Status);
        Assert.NotNull(row.ClosedAt);

        // The late completion did not reopen the closed chat and did not create a second one.
        Assert.Equal(0, await db.RemediationChats.CountAsync(candidate =>
            candidate.TaskId == graph.Task.Id && candidate.Status != RemediationChatStatus.Closed));
        Assert.Equal(1, await db.RemediationChats.CountAsync(candidate =>
            candidate.TaskId == graph.Task.Id));
    }

    [Fact]
    public async Task NewConversation_DuringAnInFlightSend_KeepsTheOldChatClosedAndTheNewOneOpen()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var service = CreateService(out var agent);
        agent.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = await GetChatAsync(service, graph);

        var send = service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Agree on a fix before retrying.");
        await agent.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var replacement = await service.StartNewAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.True(replacement.Succeeded);
        Assert.NotEqual(chat.Id, replacement.Chat?.Id);
        Assert.Equal(RemediationChatStatus.Active, replacement.Chat?.Status);
        Assert.True(agent.Stopped);

        agent.Answer = "Late answer that must stay in the old conversation.";
        agent.Gate.TrySetResult();
        var late = await send.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(late.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, late.Chat?.Status);
        Assert.DoesNotContain(
            late.Chat!.Messages,
            message => message.Author == RemediationChatAuthor.Agent);

        await using var db = Database.CreateDbContext();
        var live = await db.RemediationChats
            .AsNoTracking()
            .SingleAsync(candidate =>
                candidate.TaskId == graph.Task.Id &&
                candidate.Status != RemediationChatStatus.Closed);
        Assert.Equal(replacement.Chat!.Id, live.Id);
        Assert.Equal(2, await db.RemediationChats.CountAsync(candidate => candidate.TaskId == graph.Task.Id));
    }

    [Fact]
    public async Task Send_WhileTheAgentIsAnswering_ReportsWaitingAndRejectsASecondMessage()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var service = CreateService(out var agent);
        agent.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = await GetChatAsync(service, graph);

        var first = service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "First question");

        await agent.AskEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var waiting = await service.GetOrCreateAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.Equal(RemediationChatStatus.Waiting, waiting.Chat?.Status);

        var second = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Second question");
        Assert.False(second.Succeeded);
        Assert.Contains("still answering", second.Error, StringComparison.OrdinalIgnoreCase);

        agent.Gate.TrySetResult();
        var firstResult = await first;
        Assert.True(firstResult.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, firstResult.Chat?.Status);
    }

    [Fact]
    public async Task Stop_ClosesTheConversationAndNewStartsAFreshOneWithoutLosingTheTask()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);
        var service = CreateService(out var agent);
        var chat = await GetChatAsync(service, graph);
        var answered = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Agree on a fix before retrying.");
        Assert.True(answered.Succeeded);

        var stopped = await service.StopAsync(chat.Id, graph.Project.Id, FailureViewer.LocalAdmin);

        Assert.True(stopped.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, stopped.Chat?.Status);
        Assert.True(agent.Stopped);
        Assert.Contains(
            stopped.Chat!.Messages,
            message => message.Kind == RemediationChatMessageKind.Notice);

        var replacement = await service.StartNewAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);

        Assert.True(replacement.Succeeded);
        Assert.NotEqual(chat.Id, replacement.Chat?.Id);
        Assert.Equal(RemediationChatStatus.Active, replacement.Chat?.Status);
        Assert.Contains("Acceptance criteria", replacement.Chat!.ContextMessage!.Content, StringComparison.Ordinal);

        await using var db = Database.CreateDbContext();
        Assert.Equal(2, await db.RemediationChats.CountAsync(row => row.TaskId == graph.Task.Id));
        Assert.Equal(1, await db.RemediationChats.CountAsync(row =>
            row.TaskId == graph.Task.Id && row.Status != RemediationChatStatus.Closed));
        var task = await db.TaskItems.AsNoTracking().SingleAsync(row => row.Id == graph.Task.Id);
        Assert.Equal(WorkItemStatus.Blocked, task.Status);
    }

    [Fact]
    public async Task MissingRun_IsHonestAndAnExpiredSessionIsReportedThenReplaced()
    {
        var graph = await SeedBlockedGraphAsync();
        var service = CreateService(out var agent);

        var noRun = await GetChatAsync(service, graph);
        Assert.False(noRun.HasRun);
        Assert.Contains("No diff stat is recorded", noRun.ContextMessage!.Content, StringComparison.Ordinal);
        Assert.Contains("No run", noRun.ContextMessage.Content, StringComparison.OrdinalIgnoreCase);

        agent.Answer = "First answer";
        var answered = await service.SendAsync(
            noRun.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "First question");
        Assert.True(answered.Succeeded);

        agent.AskException = new OpenCodeProtocolException(
            "OpenCode get messages failed with HTTP 404.",
            HttpStatusCode.NotFound);
        var expired = await service.SendAsync(
            noRun.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Second question");

        Assert.True(expired.Succeeded);
        var expiredChat = Assert.IsType<RemediationChatView>(expired.Chat);
        Assert.Equal(RemediationChatStatus.Unavailable, expiredChat.Status);
        Assert.Equal("session_expired", expiredChat.LastErrorCode);
        Assert.Null(expiredChat.OpenCodeSessionId);
        Assert.Contains(
            expiredChat.Messages,
            message => message.Kind == RemediationChatMessageKind.Notice &&
                       message.Content.Contains("expired", StringComparison.OrdinalIgnoreCase));

        agent.AskException = null;
        agent.Answer = "Second answer";
        var recovered = await service.SendAsync(
            noRun.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Third question");

        Assert.True(recovered.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, recovered.Chat?.Status);
        Assert.Equal(2, agent.CreateCalls);
        Assert.Contains("Acceptance criteria", agent.Prompts[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorization_OtherProjectIsNotFoundAndAViewerWithoutTheProjectIsForbidden()
    {
        var first = await SeedBlockedGraphAsync();
        var second = await SeedBlockedGraphAsync();
        var service = CreateService(out _);

        var crossProject = await service.GetOrCreateAsync(
            second.Task.Id,
            first.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.Equal(RemediationChatLookupStatus.NotFound, crossProject.Status);
        Assert.Null(crossProject.Chat);

        var forbidden = await service.GetOrCreateAsync(
            first.Task.Id,
            first.Project.Id,
            FailureViewer.ForProjects(Guid.NewGuid()));
        Assert.Equal(RemediationChatLookupStatus.Forbidden, forbidden.Status);
        Assert.Null(forbidden.Chat);

        var member = await service.GetOrCreateAsync(
            first.Task.Id,
            first.Project.Id,
            FailureViewer.ForProjects(first.Project.Id));
        Assert.Equal(RemediationChatLookupStatus.Found, member.Status);

        await using var db = Database.CreateDbContext();
        Assert.Equal(0, await db.RemediationChats.CountAsync(chat => chat.ProjectId == second.Project.Id));
    }

    [Fact]
    public async Task Exchange_WorksWithTheProductionRetryPolicy()
    {
        var graph = await SeedBlockedGraphAsync();
        await AddRunAsync(graph);

        // Production enables EnableRetryOnFailure. The claim, completion and close statements must
        // not open a user-initiated transaction the retrying strategy refuses.
        var service = CreateService(
            out var agent,
            new FakeWorktreeGuard(),
            Fixture.CreateRetryingFactory());
        var chat = await GetChatAsync(service, graph);

        var sent = await service.SendAsync(
            chat.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin,
            "Agree on a fix before retrying.");

        Assert.True(sent.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, sent.Chat?.Status);
        Assert.Single(sent.Chat!.Messages, message => message.Author == RemediationChatAuthor.Agent);

        var stopped = await service.StopAsync(chat.Id, graph.Project.Id, FailureViewer.LocalAdmin);
        Assert.True(stopped.Succeeded);
        Assert.Equal(RemediationChatStatus.Closed, stopped.Chat?.Status);

        var replacement = await service.StartNewAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.True(replacement.Succeeded);
        Assert.Equal(RemediationChatStatus.Active, replacement.Chat?.Status);
    }

    private RemediationChatService CreateService(out FakeRemediationChatAgent agent)
    {
        return CreateService(out agent, new FakeWorktreeGuard());
    }

    private RemediationChatService CreateService(
        out FakeRemediationChatAgent agent,
        IRemediationChatWorktreeGuard worktreeGuard,
        IDbContextFactory<AtriumDbContext>? factory = null)
    {
        agent = new FakeRemediationChatAgent();
        var contexts = factory ?? Database.CreateFactory();
        return new RemediationChatService(
            contexts,
            new TaskFailureExplanationService(contexts, new ManualTimeProvider(Now)),
            agent,
            worktreeGuard,
            new ManualTimeProvider(Now),
            Options.Create(new RemediationChatOptions()),
            NullLogger<RemediationChatService>.Instance);
    }

    private static async Task<RemediationChatView> GetChatAsync(
        IRemediationChatService service,
        TaskGraph graph)
    {
        var lookup = await service.GetOrCreateAsync(
            graph.Task.Id,
            graph.Project.Id,
            FailureViewer.LocalAdmin);
        Assert.Equal(RemediationChatLookupStatus.Found, lookup.Status);
        return Assert.IsType<RemediationChatView>(lookup.Chat);
    }

    private async Task<TaskGraph> SeedBlockedGraphAsync()
    {
        await using var db = Database.CreateDbContext();
        var graph = await TestData.SeedTaskGraphAsync(db);
        var project = await db.Projects.SingleAsync(candidate => candidate.Id == graph.Project.Id);
        project.ReviewerRoleName = graph.Role.Name;
        var task = await db.TaskItems.SingleAsync(candidate => candidate.Id == graph.Task.Id);
        task.Title = "Repair the blocked parser change";
        task.Description = "The parser must keep the new null check.";
        task.AcceptanceCriteria = "The parser test passes and no other test regresses.";
        task.Status = WorkItemStatus.Blocked;
        task.Attempts = 3;
        task.AgentAttempts = 3;
        task.StopReason = TaskStopReason.VerifyFailed;
        task.StopDetail = "Attempt 3 of 3 ended Failed (VerifyFailed); the task is blocked and needs a human.";
        await db.SaveChangesAsync();
        return new TaskGraph(graph.Project, graph.Role, graph.Agent, task);
    }

    private async Task<Run> AddRunAsync(
        TaskGraph graph,
        string? verifyStderr = null,
        Guid? workerId = null,
        string? worktreePath = null)
    {
        await using var db = Database.CreateDbContext();
        var run = new Run
        {
            TaskId = graph.Task.Id,
            AgentInstanceId = graph.Agent.Id,
            Status = RunStatus.Failed,
            Attempt = 3,
            StartedAt = Now.AddMinutes(-20),
            EndedAt = Now.AddMinutes(-5),
            FailureReason = nameof(RunFailureReason.VerifyFailed),
            VerifyCommand = "dotnet test AgentAtrium.slnx",
            VerifyExitCode = 1,
            VerifyStdout = "Passed! - Failed: 0",
            VerifyStderr = verifyStderr ?? "Failed! - Failed: 1, Passed: 10",
            VerifyDurationMs = 4321,
            DiffStat = "2 files changed, 10 insertions(+), 3 deletions(-)",
            BranchName = "atrium/blocked-parser",
            WorktreePath = worktreePath ?? "/tmp/worktrees/blocked-parser",
            WorkerId = workerId,
            CommitSha = "0123456789abcdef0123456789abcdef01234567",
            CostUsd = 0.84m,
            Tokens = 18400
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task<WorkerNode> AddWorkerAsync(string name)
    {
        await using var db = Database.CreateDbContext();
        var worker = new WorkerNode
        {
            Name = name,
            TokenHash = Convert.ToHexString(Guid.NewGuid().ToByteArray()),
            LastSeenAt = Now
        };
        db.Workers.Add(worker);
        await db.SaveChangesAsync();
        return worker;
    }

    private async Task AddReviewAsync(Guid runId, Guid taskId, string summary, string feedback)
    {
        await using var db = Database.CreateDbContext();
        var payload = new ReviewApprovalPayload
        {
            TaskId = taskId,
            RunId = runId,
            Attempt = 3,
            Verdict = ReviewVerdict.Reject,
            Summary = summary,
            Feedback = feedback,
            Findings =
            [
                new ReviewFinding(
                    "src/Parser.cs",
                    42,
                    ReviewFindingSeverity.Blocker,
                    "Null dereference after the token check.")
            ],
            Reviewer = new ReviewReviewerInfo { AgentName = "Nova", RoleName = "Reviewer" },
            CreatedAt = Now.AddMinutes(-3)
        };
        db.Approvals.Add(new Approval
        {
            RunId = runId,
            Kind = ReviewSchema.ReviewKind,
            PayloadJson = ReviewJson.Serialize(payload),
            Status = ApprovalStatus.Rejected,
            CreatedAt = Now.AddMinutes(-3)
        });
        await db.SaveChangesAsync();
    }

    private async Task AddEventAsync(Guid runId, string type, string payloadJson, DateTimeOffset createdAt)
    {
        await using var db = Database.CreateDbContext();
        db.RunEvents.Add(new RunEvent
        {
            RunId = runId,
            Type = type,
            PayloadJson = payloadJson,
            CreatedAt = createdAt
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds another project with a default team and one team role. It proves that a team-scoped
    /// role row sharing a role name can never be borrowed by a project settings lookup.
    /// </summary>
    private async Task<string> SeedForeignTeamRoleAsync(string roleName, string agentName)
    {
        await using var db = Database.CreateDbContext();
        var project = new Project
        {
            Name = $"foreign-chat-{Guid.NewGuid():N}",
            RepoPath = "/tmp/agentatrium-tests",
            DefaultBranch = "dev",
            CreatedAt = Now
        };
        var team = new Team
        {
            Project = project,
            Name = "Delivery",
            Slug = "delivery",
            Color = "#f472b6",
            IsDefault = true,
            CreatedAt = Now,
            UpdatedAt = Now
        };
        db.Projects.Add(project);
        db.Teams.Add(team);
        db.Roles.Add(new Role
        {
            Name = roleName,
            AgentName = agentName,
            SystemPrompt = "A foreign team role.",
            PermissionsJson = "{}",
            Team = team
        });
        await db.SaveChangesAsync();
        return agentName;
    }

    /// <summary>A read-only chat seam; it records prompts and never touches git, shell or tasks.</summary>
    private sealed class FakeRemediationChatAgent : IRemediationChatAgent
    {
        private int _session;

        public List<(string Directory, string Title, string AgentName)> CreatedSessions { get; } = [];
        public List<string> Prompts { get; } = [];
        public int CreateCalls { get; private set; }
        public int AskCalls { get; private set; }
        public bool Stopped { get; private set; }
        public string? Answer { get; set; } = "Proposed fix: add the null guard and rerun the parser test.";
        public Exception? CreateException { get; set; }
        public Exception? AskException { get; set; }
        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource AskEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> CreateSessionAsync(
            string directory,
            string title,
            string agentName,
            CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            if (CreateException is not null)
            {
                throw CreateException;
            }

            CreatedSessions.Add((directory, title, agentName));
            _session++;
            return Task.FromResult($"ses_chat_{_session}");
        }

        public async Task<string?> AskAsync(
            string sessionId,
            string text,
            CancellationToken cancellationToken = default)
        {
            AskCalls++;
            Prompts.Add(text);
            AskEntered.TrySetResult();
            if (Gate is not null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            if (AskException is not null)
            {
                throw AskException;
            }

            return Answer;
        }

        public Task StopAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Stopped = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>Returns queued opaque worktree snapshots, without touching git.</summary>
    private sealed class FakeWorktreeGuard : IRemediationChatWorktreeGuard
    {
        public Queue<RemediationChatWorktreeSnapshot?> States { get; } = new();

        public List<string?> Paths { get; } = [];

        public List<Guid?> WorkerIds { get; } = [];

        public int Calls { get; private set; }

        public Task<RemediationChatWorktreeSnapshot> CaptureStateAsync(
            string? worktreePath,
            Guid? workerId,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Paths.Add(worktreePath);
            WorkerIds.Add(workerId);
            var next = States.Count > 0
                ? States.Dequeue()
                : null;
            return Task.FromResult(next ?? RemediationChatWorktreeSnapshot.Failed(null));
        }
    }
}
