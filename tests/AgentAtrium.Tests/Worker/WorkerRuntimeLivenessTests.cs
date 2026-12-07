using System.Collections.Concurrent;
using System.Threading.Channels;
using AgentAtrium.Core.Workers;
using AgentAtrium.Worker.Core;

namespace AgentAtrium.Tests.Worker;

/// <summary>
/// The command poll loop must keep claiming while commands execute. A hung OpenCode wait may not
/// take the git lane (or a later OpenCode command) with it, and its own deadline must turn into a
/// failed result instead of an online-looking worker that never answers the server.
/// </summary>
public sealed class WorkerRuntimeLivenessTests
{
    [Fact]
    public async Task WorkerRuntime_KeepsLanesIndependentWhenACommandHangs()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new HangingWaitExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ExecutorAbandonGrace = TimeSpan.FromMilliseconds(250),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            DeadlineResolver = (kind, _) => kind == WorkerCommandKinds.OpenCodeWait
                ? TimeSpan.FromSeconds(3)
                : TimeSpan.FromSeconds(10)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var hung = api.Enqueue(
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_hung","deadline":"2026-12-03T12:10:00+00:00"}""");
        var git = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");
        var live = api.Enqueue(WorkerCommandKinds.OpenCodeLive, "{}");
        var later = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"later"}""");

        // The git lane is independent: its result arrives while the OpenCode wait is still hung.
        var gitResult = await api.WaitForResultAsync(git.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gitResult.Success);
        Assert.False(api.IsCompleted(hung.Id));
        Assert.True(executor.WaitStarted.Task.IsCompleted);
        Assert.False(executor.WaitCancelled.Task.IsCompleted);

        // The live lane is independent too: the board keeps seeing the worker while a run's wait
        // still blocks the OpenCode lane.
        var liveResult = await api.WaitForResultAsync(live.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(liveResult.Success);
        Assert.False(api.IsCompleted(hung.Id));

        // The hung command is cancelled at its deadline and reported as a failure, not left to the
        // server's waiter. The runtime stays Online so the heartbeat keeps extending leases.
        var hungResult = await api.WaitForResultAsync(hung.Id).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(hungResult.Success);
        Assert.Contains("timed out", hungResult.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        // The OpenCode lane recovers and the command queued behind the hung one still runs.
        var laterResult = await api.WaitForResultAsync(later.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(laterResult.Success);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkerRuntimeState.Stopped, runtime.Status.State);
    }

    [Fact]
    public async Task WorkerRuntime_StopsEvenWhenAnExecutorIgnoresCancellation()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new NeverCompletingExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ExecutorAbandonGrace = TimeSpan.FromMilliseconds(50),
            ShutdownTimeout = TimeSpan.FromSeconds(2),
            DeadlineResolver = (_, _) => TimeSpan.FromSeconds(30)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        api.Enqueue(
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_stuck","deadline":"2026-12-03T12:10:00+00:00"}""");
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The executor ignores its cancellation token. Stop must abandon it after the grace and
        // still return within the configured shutdown bound.
        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorkerRuntimeState.Stopped, runtime.Status.State);
    }

    [Fact]
    public void WorkerCommandTimeouts_MapKindsToTheSharedServerDeadlines()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromMinutes(5), WorkerCommandTimeouts.Git);
        Assert.Equal(
            WorkerCommandTimeouts.Git,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.GitResolveHandle, "{}"));
        Assert.Equal(
            WorkerCommandTimeouts.OpenCode,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.OpenCodeCreateSession, "{}"));
        Assert.Equal(
            TimeSpan.FromSeconds(42),
            WorkerCommandTimeouts.ForCommand(
                WorkerCommandKinds.OpenCodeCreateSession,
                """{"timeoutMilliseconds":42000}"""));
        Assert.Equal(
            WorkerCommandTimeouts.OpenCode,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.OpenCodeInterrupt, "{}"));
        Assert.Equal(
            WorkerCommandTimeouts.OpenCode,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.OpenCodePrompt, "{}"));
        Assert.Equal(
            WorkerCommandTimeouts.OpenCodePrompt,
            WorkerCommandTimeouts.ForCommand(
                WorkerCommandKinds.OpenCodePrompt,
                """{"timeoutMilliseconds":60000}"""));
        Assert.Equal(
            WorkerCommandTimeouts.FileWrite,
            WorkerCommandTimeouts.ForCommand(WorkerCommandKinds.FileWrite, "{}"));

        Assert.Equal(
            TimeSpan.FromMinutes(8),
            WorkerCommandTimeouts.OpenCodeWait(now.AddMinutes(2), now));
        Assert.Equal(
            TimeSpan.FromMinutes(1),
            WorkerCommandTimeouts.OpenCodeWait(now.AddMinutes(-30), now));

        Assert.Equal(
            TimeSpan.FromMinutes(5.5),
            WorkerCommandTimeouts.CommandRun(30_000));
        Assert.Equal(TimeSpan.FromHours(6), WorkerCommandTimeouts.CommandRun(-1));
    }

    private sealed class QueueWorkerApiClient : IWorkerApiClient
    {
        private readonly Channel<WorkerCommandView> _commands =
            Channel.CreateUnbounded<WorkerCommandView>();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<WorkerCommandResultRequest>>
            _results = new();

        public TaskCompletionSource FirstHeartbeat { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WorkerCommandView Enqueue(string kind, string payloadJson)
        {
            var command = new WorkerCommandView(
                Guid.NewGuid(),
                kind,
                payloadJson,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddMinutes(10));
            _commands.Writer.TryWrite(command);
            return command;
        }

        public Task<WorkerCommandResultRequest> WaitForResultAsync(Guid commandId) =>
            _results.GetOrAdd(
                commandId,
                _ => new TaskCompletionSource<WorkerCommandResultRequest>(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public bool IsCompleted(Guid commandId) =>
            _results.TryGetValue(commandId, out var result) && result.Task.IsCompleted;

        public Task<WorkerHeartbeatResponse> HeartbeatAsync(
            WorkerHeartbeatRequest request,
            CancellationToken cancellationToken = default)
        {
            FirstHeartbeat.TrySetResult();
            return Task.FromResult(new WorkerHeartbeatResponse(
                Guid.NewGuid(),
                "erik-pc",
                DateTimeOffset.UtcNow,
                WorkerTokens.OnlineSeconds,
                ["worker"]));
        }

        public Task<WorkerView> GetMeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new WorkerView(
                Guid.NewGuid(),
                "erik-pc",
                "PC",
                "Windows",
                "0.1.0",
                [],
                ["worker"],
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                null));

        public async Task<WorkerCommandView?> NextCommandAsync(
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await _commands.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public Task CompleteCommandAsync(
            Guid commandId,
            WorkerCommandResultRequest result,
            CancellationToken cancellationToken = default)
        {
            var completion = _results.GetOrAdd(
                commandId,
                _ => new TaskCompletionSource<WorkerCommandResultRequest>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            completion.TrySetResult(result);
            return Task.CompletedTask;
        }

        public void Dispose() => _commands.Writer.TryComplete();
    }

    private sealed class HangingWaitExecutor : IWorkerCommandExecutor
    {
        public TaskCompletionSource WaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (kind == WorkerCommandKinds.OpenCodeWait)
            {
                WaitStarted.TrySetResult();
                var result = new TaskCompletionSource<string>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() =>
                {
                    WaitCancelled.TrySetResult();
                    result.TrySetCanceled(cancellationToken);
                });
                return result.Task;
            }

            return Task.FromResult(kind switch
            {
                WorkerCommandKinds.GitResolveHandle =>
                    """{"path":"/work","branch":"feat/test","workerId":"4c0f9f5e-6a16-4fc6-9d5a-3b4b2c6f7a10"}""",
                WorkerCommandKinds.OpenCodeCreateSession =>
                    """{"id":"ses_later","directory":"/work","title":"later"}""",
                _ => "null"
            });
        }
    }

    private sealed class NeverCompletingExecutor : IWorkerCommandExecutor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "agentatrium-worker-liveness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }
    }
}
