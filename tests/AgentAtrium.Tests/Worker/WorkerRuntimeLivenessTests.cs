using System.Collections.Concurrent;
using System.Net;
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
    public async Task WorkerRuntime_HeartbeatReportsTheBuildCommitAndVersion()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(api.LastHeartbeatRequest);
        Assert.NotNull(api.LastHeartbeatRequest!.BuildCommit);
        Assert.Equal(WorkerBuildInfo.BuildCommit, api.LastHeartbeatRequest.BuildCommit);
        Assert.Equal(WorkerBuildInfo.AppVersion, api.LastHeartbeatRequest.AppVersion);
        Assert.Equal(60, api.LastHeartbeatRequest.HeartbeatSeconds);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_AdvertisesTheUpdateCapabilityOnlyWhenItCanResolveItsSource()
    {
        using var withSource = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(withSource.Path, ".git"));
        Directory.CreateDirectory(Path.Combine(withSource.Path, "src", "AgentAtrium.Worker"));
        await File.WriteAllTextAsync(
            Path.Combine(withSource.Path, "src", "AgentAtrium.Worker", "AgentAtrium.Worker.csproj"),
            "<Project />");
        var api = new QueueWorkerApiClient();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10)
        };
        var withSourceConfig = new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = withSource.Path,
            UpdateInstallDirectory = withSource.Path,
            HeartbeatSeconds = 60
        };

        // Source resolution is platform-independent; only the detached applier is Windows-specific.
        Assert.NotNull(WorkerUpdateSource.Resolve(
            withSourceConfig.UpdateSourcePath,
            withSourceConfig.ResolveInstallDirectory()));

        await using (var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options))
        {
            await runtime.StartAsync(withSourceConfig);
            await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

            if (OperatingSystem.IsWindows())
            {
                Assert.Contains(
                    WorkerCapabilities.WorkerUpdate,
                    api.LastHeartbeatRequest!.Capabilities!);
            }
            else
            {
                // Linux/headless workers are deployed by the operator's publish script, not self-updated.
                Assert.DoesNotContain(
                    WorkerCapabilities.WorkerUpdate,
                    api.LastHeartbeatRequest!.Capabilities!);
            }

            await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        using var withoutSource = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(withoutSource.Path, ".git"));
        var withoutSourceConfig = new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = withoutSource.Path,
            UpdateInstallDirectory = withoutSource.Path,
            HeartbeatSeconds = 60
        };
        Assert.Null(WorkerUpdateSource.Resolve(
            withoutSourceConfig.UpdateSourcePath,
            withoutSourceConfig.ResolveInstallDirectory()));

        var secondApi = new QueueWorkerApiClient();
        await using (var runtime = new WorkerRuntime(_ => secondApi, _ => new NoOpExecutor(), options))
        {
            await runtime.StartAsync(withoutSourceConfig);
            await secondApi.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.DoesNotContain(
                WorkerCapabilities.WorkerUpdate,
                secondApi.LastHeartbeatRequest!.Capabilities!);
            await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WorkerRuntime_RequestsARestartAfterAWorkerUpdate()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        var restart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.RestartRequested += () => restart.TrySetResult();
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var command = api.Enqueue(
            WorkerCommandKinds.WorkerUpdate,
            """{"sourcePath":"/work","expectedCommit":"new1234"}""");

        var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Success);
        // The host must stop this process so the detached applier can swap the staged build.
        await restart.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_RetriesATransientResultPostAndCompletesTheCommand()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { RemainingCompletionFailures = 1 };
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            CompletionAttempts = 3,
            CompletionRetryBaseDelay = TimeSpan.FromMilliseconds(10),
            CompletionRetryMaxDelay = TimeSpan.FromMilliseconds(20)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var command = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");
        var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
        Assert.Equal(2, api.CompletionAttempts);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);
        await WaitForStatusMessageAsync(runtime, "Command completed.");
        Assert.Null(runtime.Status.LastError);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_DoesNotRetryARealCompletionRejection()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient
        {
            RemainingCompletionFailures = 1,
            CompletionFailure = new WorkerApiException(HttpStatusCode.BadRequest, "the result was rejected")
        };
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            CompletionAttempts = 4,
            CompletionRetryBaseDelay = TimeSpan.FromMilliseconds(10),
            CompletionRetryMaxDelay = TimeSpan.FromMilliseconds(20)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var command = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");
        await WaitForStatusMessageAsync(runtime, "after 1 attempt(s).");

        Assert.Equal(1, api.CompletionAttempts);
        Assert.Contains("the result was rejected", runtime.Status.LastError, StringComparison.Ordinal);
        Assert.False(api.IsCompleted(command.Id));

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_ReportsACompletionThatLostItsRowWithoutRetryingOrClaimingSuccess()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { CompletionReturnsNotFound = true };
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            CompletionAttempts = 4,
            CompletionRetryBaseDelay = TimeSpan.FromMilliseconds(10)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var command = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");
        await WaitForStatusMessageAsync(runtime, "no longer has a live command row.");

        Assert.Equal(1, api.CompletionAttempts);
        Assert.Contains("locally", runtime.Status.Message, StringComparison.Ordinal);
        Assert.Contains("no longer has a live command row", runtime.Status.LastError, StringComparison.Ordinal);
        Assert.False(api.IsCompleted(command.Id));

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_ReportsItsInstanceAndOwnedCommandsOnHeartbeat()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new BlockingOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ExecutorAbandonGrace = TimeSpan.FromMilliseconds(250),
            ShutdownTimeout = TimeSpan.FromSeconds(5)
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

        var instance = api.LastHeartbeatRequest!.WorkerInstanceId;
        Assert.NotNull(instance);
        Assert.NotEqual(Guid.Empty, instance);
        Assert.Empty(api.LastHeartbeatRequest.ActiveCommandIds ?? []);

        var command = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"owned"}""");
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.HeartbeatNowAsync();
        Assert.Equal(instance, api.LastHeartbeatRequest!.WorkerInstanceId);
        Assert.NotNull(api.LastHeartbeatRequest.ActiveCommandIds);
        Assert.Equal(command.Id, Assert.Single(api.LastHeartbeatRequest.ActiveCommandIds));

        executor.ReleaseAll();
        var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Success);

        // The id is removed after the result is posted, so a heartbeat can never renew a finished
        // command or keep claiming it as active.
        await WaitForNoActiveCommandsAsync(runtime, api);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_RenewsCommandsItClaimedButHasNotStarted()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new BlockingOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            // One consumer means the second claimed command waits in the lane queue while the
            // first still runs. It is owned from the claim, so the heartbeat must renew it.
            OpenCodeConcurrency = 1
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

        var running = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/one","title":"running"}""");
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(5));
        var queued = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/two","title":"queued"}""");

        var deadline = DateTime.UtcNow.AddSeconds(5);
        Guid[] active = [];
        while (DateTime.UtcNow < deadline)
        {
            await runtime.HeartbeatNowAsync();
            active = api.LastHeartbeatRequest!.ActiveCommandIds?.ToArray() ?? [];
            if (active.Contains(running.Id) && active.Contains(queued.Id))
            {
                break;
            }

            await Task.Delay(10);
        }

        Assert.Contains(running.Id, active);
        Assert.Contains(queued.Id, active);
        Assert.False(api.IsCompleted(queued.Id));

        executor.ReleaseAll();
        Assert.True((await api.WaitForResultAsync(running.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(queued.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_GeneratesANewInstanceIdOnEveryStart()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new NoOpExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };

        var config = new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(config);
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var first = api.LastHeartbeatRequest!.WorkerInstanceId;
        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.StartAsync(config);
        await WaitForNewHeartbeatAsync(api, first);
        Assert.NotNull(api.LastHeartbeatRequest!.WorkerInstanceId);
        Assert.NotEqual(first, api.LastHeartbeatRequest.WorkerInstanceId);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_CancelsACommandBeforeItsAbsoluteServerDeadline()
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
            ShutdownTimeout = TimeSpan.FromSeconds(5)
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

        // The opencode.wait kind deadline is minutes away, but the server's absolute deadline for
        // this command is six seconds. The worker must use the smaller remaining budget (minus the
        // safety margin) and post the failure before the server waiter gives up.
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(6);
        var command = api.Enqueue(
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_deadline","deadline":"2026-12-03T12:10:00+00:00"}""",
            expiresAt);

        var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Success);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(executor.WaitCancelledAt);
        Assert.True(
            executor.WaitCancelledAt < expiresAt,
            $"The worker cancelled at {executor.WaitCancelledAt:O}, after the server deadline {expiresAt:O}.");
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_DoesNotExecuteAnExpiredCommand()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new CountingExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5)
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

        var command = api.Enqueue(
            WorkerCommandKinds.GitResolveHandle,
            "{}",
            DateTimeOffset.UtcNow.AddSeconds(-1));

        var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Success);
        Assert.Contains("expired", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, executor.Calls);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRuntime_DoesNotRetryAResultPostPastTheCommandDeadline()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { RemainingCompletionFailures = int.MaxValue };
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            // Show that it is the absolute deadline, not the kind deadline, that stops the retry.
            ExpirySafetyMargin = TimeSpan.Zero,
            CompletionAttempts = 4,
            CompletionRetryBaseDelay = TimeSpan.FromSeconds(1),
            CompletionRetryMaxDelay = TimeSpan.FromSeconds(1)
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var command = api.Enqueue(
            WorkerCommandKinds.GitResolveHandle,
            "{}",
            DateTimeOffset.UtcNow.AddMilliseconds(250));

        // The first post fails transiently. Sleeping the one-second backoff would already be past
        // the command's deadline, so the worker must stop after that one attempt instead of posting
        // into a row the server has settled.
        await WaitForStatusMessageAsync(runtime, "after 1 attempt(s).");
        Assert.Equal(1, api.CompletionAttempts);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitForStatusMessageAsync(WorkerRuntime runtime, string fragment)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (runtime.Status.Message.Contains(fragment, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"The runtime status never contained '{fragment}'. Last status: {runtime.Status.Message}");
    }

    private static async Task WaitForNoActiveCommandsAsync(
        WorkerRuntime runtime,
        QueueWorkerApiClient api)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            await runtime.HeartbeatNowAsync();
            if (api.LastHeartbeatRequest?.ActiveCommandIds is not { Count: > 0 })
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The runtime kept reporting a completed command as active.");
    }

    private static async Task WaitForNewHeartbeatAsync(QueueWorkerApiClient api, Guid? previous)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (api.LastHeartbeatRequest is { WorkerInstanceId: { } current } &&
                current != previous)
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The restarted runtime did not send a heartbeat with a new instance id.");
    }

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
        // Generous waits: the assertions are about lane independence, not wall-clock latency, so a
        // loaded CI host must not flake the test into a false failure.
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var hung = api.Enqueue(
            WorkerCommandKinds.OpenCodeWait,
            """{"sessionId":"ses_hung","deadline":"2026-12-03T12:10:00+00:00"}""");
        var git = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");
        var live = api.Enqueue(WorkerCommandKinds.OpenCodeLive, "{}");
        var later = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"later"}""");

        // Wait for the OpenCode lane to actually enter the hung wait before asserting lane
        // independence; otherwise a fast git lane can finish first and the test reads as a flake
        // even though no ordering regressed.
        await executor.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The git lane is independent: its result arrives while the OpenCode wait is still hung.
        var gitResult = await api.WaitForResultAsync(git.Id).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(gitResult.Success);
        Assert.False(api.IsCompleted(hung.Id));
        // The git result can win the race against the OpenCode lane starting the wait; wait for
        // the start boundedly instead of assuming it already ran.
        await executor.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(executor.WaitCancelled.Task.IsCompleted);

        // The live lane is independent too: the board keeps seeing the worker while a run's wait
        // still blocks the OpenCode lane.
        var liveResult = await api.WaitForResultAsync(live.Id).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(liveResult.Success);
        Assert.False(api.IsCompleted(hung.Id));

        // The hung command is cancelled at its deadline and reported as a failure, not left to the
        // server's waiter. The runtime stays Online so the heartbeat keeps extending leases.
        var hungResult = await api.WaitForResultAsync(hung.Id).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(hungResult.Success);
        Assert.Contains("timed out", hungResult.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        // The OpenCode lane recovers and the command queued behind the hung one still runs.
        var laterResult = await api.WaitForResultAsync(later.Id).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(laterResult.Success);
        Assert.Equal(WorkerRuntimeState.Online, runtime.Status.State);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(WorkerRuntimeState.Stopped, runtime.Status.State);
    }

    [Fact]
    public async Task OpenCodeLaneAtQueueCapacity_LeavesItsBacklogPendingAndKeepsGitMoving()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new LaneAwareBlockingExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1,
            // One executing command plus one queued command fill the lane; the third OpenCode
            // command must stay Pending instead of being claimed into a full or failed lane.
            LaneQueueCapacity = 1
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

        var executing = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/one","title":"executing"}""");
        await executor.WaitForStartedAsync(1).WaitAsync(TimeSpan.FromSeconds(5));

        var queued = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/two","title":"queued"}""");
        var unclaimable = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/three","title":"unclaimable"}""");
        var git = api.Enqueue(WorkerCommandKinds.GitResolveHandle, "{}");

        // The single OpenCode consumer is busy and its queue holds one command. Git is a different
        // lane, so it must run while the OpenCode lane is saturated.
        var gitResult = await api.WaitForResultAsync(git.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(gitResult.Success);
        Assert.True(api.WasClaimed(queued.Id));
        Assert.False(api.IsCompleted(executing.Id));
        Assert.False(api.IsCompleted(queued.Id));

        // The third OpenCode command was never claimed and was not failed by the worker.
        Assert.False(api.WasClaimed(unclaimable.Id));
        Assert.Contains(api.PendingCommands, command => command.Id == unclaimable.Id);
        Assert.DoesNotContain(api.PendingCommands, command => command.Id == queued.Id);
        Assert.False(api.IsCompleted(unclaimable.Id));

        // Draining the lane lets the queued and the previously unclaimable command execute.
        executor.ReleaseAll();
        Assert.True((await api.WaitForResultAsync(executing.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(queued.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(unclaimable.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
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
    public async Task OpenCodeLane_RunsTwoCommandsConcurrently_WhenCapacityAllows()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { AgentCapacity = 2 };
        var executor = new BlockingOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 2
        };

        Assert.True(WorkerCommandRuntimeOptions.Default.OpenCodeConcurrency >= 2);

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/one","title":"one"}""");
        var second = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/two","title":"two"}""");

        await executor.WaitForStartedAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, executor.MaxActive);

        executor.ReleaseAll();
        var firstResult = await api.WaitForResultAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(5));
        var secondResult = await api.WaitForResultAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstResult.Success);
        Assert.True(secondResult.Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FullSuiteLane_QueuesUnderItsOwnCap_WhileFourCodingRunsStayActive()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { AgentCapacity = 4 };
        var executor = new LaneBlockingExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 4,
            // The separate suite limit. It must not shrink the four coding runs above.
            TestSuiteConcurrency = 2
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

        var runs = Enumerable.Range(1, 4)
            .Select(index => api.Enqueue(
                WorkerCommandKinds.OpenCodeCreateSession,
                $$"""{"directory":"/run-{{index}}","title":"run {{index}}"}"""))
            .ToArray();
        var suites = Enumerable.Range(1, 4)
            .Select(index => api.Enqueue(
                WorkerCommandKinds.CommandRun,
                $$"""{"commandLine":"dotnet test","workingDirectory":"/wt-{{index}}","fullTestSuite":true}"""))
            .ToArray();

        // Four coding sessions and the two available suite slots start; the other two suites wait
        // in the lane instead of starting a third build beside them.
        await executor.WaitForStartedAsync(6).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(4, executor.MaxActiveOpenCode);
        Assert.Equal(2, executor.ActiveSuites);
        Assert.Equal(2, executor.StartedSuites);
        Assert.All(runs, run => Assert.True(api.WasClaimed(run.Id)));

        executor.ReleaseAll();
        foreach (var command in runs.Concat(suites))
        {
            var result = await api.WaitForResultAsync(command.Id).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result.Success);
        }

        Assert.Equal(2, executor.MaxActiveSuites);
        Assert.Equal(2, runtime.TestSuiteLaneWidth);
        Assert.Equal(4, runtime.OpenCodeLaneWidth);
        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Heartbeat_AppliesTheServerSuiteCapButReportsTheWorkerDefault()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient
        {
            AgentCapacity = 2,
            // The operator override widens the lane at run time.
            EffectiveTestSuiteCapacity = 4
        };
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 2,
            // The worker's own default. It must stay the reported fallback so clearing the
            // override returns the lane to this value, not to the widened one.
            TestSuiteConcurrency = 2
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => new NoOpExecutor(), options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (runtime.TestSuiteLaneWidth != 4 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(4, runtime.TestSuiteLaneWidth);
        Assert.Equal(2, api.LastHeartbeatRequest!.TestSuiteCapacity);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenCodeLane_WidensToTheRosterCapacityReportedByAHeartbeat()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { AgentCapacity = 2 };
        var executor = new BlockingOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            // The local default is one, which would serialize the two-agent roster behind the
            // first session; the heartbeat must widen the lane without a restart.
            OpenCodeConcurrency = 1
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60,
            OpenCodeConcurrency = 1
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (runtime.OpenCodeLaneWidth < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, runtime.OpenCodeLaneWidth);

        var first = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/one","title":"one"}""");
        var second = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/two","title":"two"}""");

        await executor.WaitForStartedAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, executor.MaxActive);

        executor.ReleaseAll();
        await api.WaitForResultAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(5));
        await api.WaitForResultAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenCodeLane_ShrinksAfterACapDropWithoutKillingActiveCommandsAndRewidens()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { AgentCapacity = 3 };
        var executor = new GatedOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 3
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, options);
        await runtime.StartAsync(new WorkerConfig
        {
            ServerUrl = "https://atrium.test",
            Token = "token",
            RepoRoot = directory.Path,
            HeartbeatSeconds = 60,
            OpenCodeConcurrency = 3
        });
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForLaneWidthAsync(runtime, width => width == 3);

        // Two active commands hold their consumers; the third consumer is idle.
        var first = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/one","title":"one"}""");
        var second = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/two","title":"two"}""");
        await executor.WaitForStartedAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, executor.Active);

        // A heartbeat with a lower roster/effective cap must narrow the lane. The idle consumer
        // retires immediately; the two active ones keep running and are not cancelled.
        api.AgentCapacity = 1;
        await runtime.HeartbeatNowAsync();
        await WaitForLaneWidthAsync(runtime, width => width <= 2);
        Assert.Equal(2, executor.Active);
        Assert.False(api.IsCompleted(first.Id));
        Assert.False(api.IsCompleted(second.Id));

        // The reported physical capacity is the machine's starting/widened width, not the throttled
        // one, so a low roster cannot make the worker look unable to serve a later boost.
        await runtime.HeartbeatNowAsync();
        Assert.Equal(
            3,
            api.LastHeartbeatRequest!.OpenCodeLaneCapacity
                - runtime.OpenCodeReviewLaneWidth
                - runtime.OpenCodeLiveLaneWidth);

        // Finishing the active commands drains the two consumers that were above the new target,
        // leaving exactly the target width.
        executor.ReleaseAll();
        var firstResult = await api.WaitForResultAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(5));
        var secondResult = await api.WaitForResultAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstResult.Success);
        Assert.True(secondResult.Success);
        await WaitForLaneWidthAsync(runtime, width => width == 1);

        // New commands respect the lower width: only one starts even though two are waiting.
        var third = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/three","title":"three"}""");
        var fourth = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/four","title":"four"}""");
        await executor.WaitForStartedAsync(3).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.Equal(3, executor.Started);
        Assert.Equal(1, executor.Active);

        executor.ReleaseAll();
        await WaitForLaneWidthAsync(runtime, width => width == 1);
        await executor.WaitForStartedAsync(4).WaitAsync(TimeSpan.FromSeconds(5));
        executor.ReleaseAll();
        Assert.True((await api.WaitForResultAsync(third.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(fourth.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);

        // A later raise re-widens the lane and the new consumers really run concurrently.
        api.AgentCapacity = 3;
        await runtime.HeartbeatNowAsync();
        await WaitForLaneWidthAsync(runtime, width => width == 3);

        var fifth = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/five","title":"five"}""");
        var sixth = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/six","title":"six"}""");
        var seventh = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/seven","title":"seven"}""");
        await executor.WaitForStartedAsync(7).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, executor.Active);
        executor.ReleaseAll();
        Assert.True((await api.WaitForResultAsync(fifth.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(sixth.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(seventh.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitForLaneWidthAsync(
        WorkerRuntime runtime,
        Func<int, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate(runtime.OpenCodeLaneWidth) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(
            predicate(runtime.OpenCodeLaneWidth),
            $"The OpenCode lane width was {runtime.OpenCodeLaneWidth}.");
    }

    [Fact]
    public async Task A_HardwareCapacityCappedRoster_DoesNotShrinkTheReservedReviewerLane()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        // The server sends a capped roster (one run session) but the reviewer lane is separate and
        // must keep its configured width so a review never queues behind the builder cap.
        var api = new QueueWorkerApiClient { AgentCapacity = 1 };
        var executor = new BlockingOpenCodeExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1,
            OpenCodeReviewConcurrency = 2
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

        Assert.Equal(1, runtime.OpenCodeLaneWidth);
        Assert.Equal(2, runtime.OpenCodeReviewLaneWidth);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ReviewerCommand_GetsASlotWhileEveryRunLaneSlotIsBusy()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new ReviewerAwareExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1,
            OpenCodeReviewConcurrency = 1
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

        // The active run occupies the only run slot. A reviewer create-session must still get a
        // consumer from the reserved lane, otherwise it would sit behind the run until its
        // 660-second server deadline.
        var run = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"Active run"}""");
        await executor.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var review = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"Review: active run","reviewer":true}""");

        var reviewResult = await api.WaitForResultAsync(review.Id).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(reviewResult.Success);
        Assert.False(api.IsCompleted(run.Id));
        Assert.True(executor.ReviewStarted.Task.IsCompleted);

        executor.ReleaseRun();
        var runResult = await api.WaitForResultAsync(run.Id).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(runResult.Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void WorkerCommandLanes_ReserveReviewerCommandsForTheirOwnLane()
    {
        Assert.Equal(
            WorkerCommandLane.OpenCode,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodeCreateSession,
                """{"title":"run"}"""));
        Assert.Equal(
            WorkerCommandLane.OpenCodeReview,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodeWait,
                """{"sessionId":"ses_review","reviewer":true}"""));
        Assert.Equal(
            WorkerCommandLane.OpenCode,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodeWait,
                """{"sessionId":"ses_run","reviewer":false}"""));
        Assert.False(WorkerCommandLanes.IsReviewerPayload("not json"));
    }

    [Fact]
    public void WorkerCommandLanes_ReserveChatCommandsForTheirOwnLane()
    {
        Assert.Equal(
            WorkerCommandLane.OpenCodeChat,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodeCreateSession,
                """{"directory":"/work","title":"Remediation","chat":true}"""));
        Assert.Equal(
            WorkerCommandLane.OpenCodeChat,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodeWait,
                """{"sessionId":"ses_chat","chat":true}"""));
        Assert.Equal(
            WorkerCommandLane.OpenCodeReview,
            WorkerCommandLanes.Resolve(
                WorkerCommandKinds.OpenCodePrompt,
                """{"sessionId":"ses_review","reviewer":true,"chat":false}"""));
        Assert.True(WorkerCommandLanes.IsChatPayload("""{"chat":true}"""));
        Assert.False(WorkerCommandLanes.IsChatPayload("not json"));
    }

    [Fact]
    public async Task ChatCommand_GetsASlotWhileRunAndReviewerLanesAreBusy()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient();
        var executor = new ChatAwareExecutor();
        var options = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1,
            OpenCodeReviewConcurrency = 1,
            OpenCodeChatConcurrency = 1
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

        var run = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"Active run"}""");
        await executor.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var review = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"Review","reviewer":true}""");
        await executor.ReviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Both the builder run lane and the reserved reviewer lane are occupied. The chat has its
        // own bounded slot, so it must not queue behind either of them.
        var chat = api.Enqueue(
            WorkerCommandKinds.OpenCodeCreateSession,
            """{"directory":"/work","title":"Remediation","chat":true}""");

        var chatResult = await api.WaitForResultAsync(chat.Id).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(chatResult.Success);
        Assert.True(executor.ChatStarted.Task.IsCompleted);
        Assert.False(api.IsCompleted(run.Id));
        Assert.False(api.IsCompleted(review.Id));

        executor.ReleaseRun();
        executor.ReleaseReview();
        Assert.True((await api.WaitForResultAsync(run.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.True((await api.WaitForResultAsync(review.Id).WaitAsync(TimeSpan.FromSeconds(5))).Success);

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StartOptions_ReplaceTheConstructorLaneWidthForTheSavedConfig()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, ".git"));
        var api = new QueueWorkerApiClient { AgentCapacity = 2 };
        var executor = new BlockingOpenCodeExecutor();
        // The constructor default keeps the worker serial while the saved config asks for two
        // lanes; StartAsync must use the per-start options a host derives from WorkerConfig.
        var constructorOptions = new WorkerCommandRuntimeOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            PollFailureDelay = TimeSpan.FromMilliseconds(10),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            OpenCodeConcurrency = 1
        };

        await using var runtime = new WorkerRuntime(_ => api, _ => executor, constructorOptions);
        await runtime.StartAsync(
            new WorkerConfig
            {
                ServerUrl = "https://atrium.test",
                Token = "token",
                RepoRoot = directory.Path,
                HeartbeatSeconds = 60,
                OpenCodeConcurrency = 2
            },
            WorkerCommandRuntimeOptions.FromConfig(new WorkerConfig { OpenCodeConcurrency = 2 }));
        await api.FirstHeartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var first = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/one","title":"one"}""");
        var second = api.Enqueue(WorkerCommandKinds.OpenCodeCreateSession, """{"directory":"/two","title":"two"}""");

        await executor.WaitForStartedAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, executor.MaxActive);

        executor.ReleaseAll();
        await api.WaitForResultAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(5));
        await api.WaitForResultAsync(second.Id).WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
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

        // The old five-minute prompt floor outlived a shorter server waiter and let the worker
        // mutate the checkout after the run had already failed. The prompt deadline now stays
        // inside the server's configured deadline plus its grace.
        var promptDeadline = WorkerCommandTimeouts.ForCommand(
            WorkerCommandKinds.OpenCodePrompt,
            """{"timeoutMilliseconds":60000}""");
        Assert.Equal(TimeSpan.FromSeconds(60), promptDeadline);
        Assert.True(
            promptDeadline <= TimeSpan.FromSeconds(60) + WorkerCommandTimeouts.OpenCodeCommandGrace);
        Assert.Equal(
            WorkerCommandTimeouts.OpenCodePromptMinimum,
            WorkerCommandTimeouts.ForCommand(
                WorkerCommandKinds.OpenCodePrompt,
                """{"timeoutMilliseconds":1000}"""));
        Assert.True(
            WorkerCommandTimeouts.OpenCodePromptMinimum <= WorkerCommandTimeouts.OpenCodeCommandGrace);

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

        // A normal command keeps its kind deadline; only a nearer absolute expiry shortens it.
        var margin = WorkerCommandTimeouts.ExpirySafetyMargin;
        Assert.Equal(
            WorkerCommandTimeouts.Git,
            WorkerCommandTimeouts.ClampToExpiry(
                WorkerCommandTimeouts.Git,
                now.AddMinutes(30),
                now,
                margin));
        Assert.Equal(
            WorkerCommandTimeouts.Git,
            WorkerCommandTimeouts.ClampToExpiry(WorkerCommandTimeouts.Git, null, now, margin));
        Assert.Equal(
            TimeSpan.FromSeconds(55),
            WorkerCommandTimeouts.ClampToExpiry(
                WorkerCommandTimeouts.Git,
                now.AddMinutes(1),
                now,
                TimeSpan.FromSeconds(5)));
        Assert.Equal(
            TimeSpan.Zero,
            WorkerCommandTimeouts.ClampToExpiry(
                WorkerCommandTimeouts.Git,
                now.AddSeconds(1),
                now,
                TimeSpan.FromSeconds(5)));
    }

    private sealed class QueueWorkerApiClient : IWorkerApiClient
    {
        private readonly object _commandGate = new();
        private readonly List<WorkerCommandView> _pendingCommands = [];
        private readonly HashSet<Guid> _claimedCommands = [];
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<WorkerCommandResultRequest>>
            _results = new();

        public TaskCompletionSource FirstHeartbeat { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WorkerHeartbeatRequest? LastHeartbeatRequest { get; private set; }

        public WorkerCommandView Enqueue(
            string kind,
            string payloadJson,
            DateTimeOffset? expiresAt = null)
        {
            var now = DateTimeOffset.UtcNow;
            var command = new WorkerCommandView(
                Guid.NewGuid(),
                kind,
                payloadJson,
                now,
                now.AddMinutes(10),
                expiresAt ?? now.AddMinutes(10));
            lock (_commandGate)
            {
                _pendingCommands.Add(command);
            }

            return command;
        }

        /// <summary>Commands a lane-aware server has not claimed; they are still Pending.</summary>
        public IReadOnlyList<WorkerCommandView> PendingCommands
        {
            get
            {
                lock (_commandGate)
                {
                    return _pendingCommands.ToArray();
                }
            }
        }

        /// <summary>True when the fake server handed the command to the worker.</summary>
        public bool WasClaimed(Guid commandId)
        {
            lock (_commandGate)
            {
                return _claimedCommands.Contains(commandId);
            }
        }

        public Task<WorkerCommandResultRequest> WaitForResultAsync(Guid commandId) =>
            _results.GetOrAdd(
                commandId,
                _ => new TaskCompletionSource<WorkerCommandResultRequest>(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public bool IsCompleted(Guid commandId) =>
            _results.TryGetValue(commandId, out var result) && result.Task.IsCompleted;

        /// <summary>The roster width the server reports. Tests raise it to prove lane widening.</summary>
        public int AgentCapacity { get; set; } = 1;

        /// <summary>The separate full-suite cap the server applies. Null leaves the worker default.</summary>
        public int? EffectiveTestSuiteCapacity { get; set; }

        public Task<WorkerHeartbeatResponse> HeartbeatAsync(
            WorkerHeartbeatRequest request,
            CancellationToken cancellationToken = default)
        {
            LastHeartbeatRequest = request;
            FirstHeartbeat.TrySetResult();
            return Task.FromResult(new WorkerHeartbeatResponse(
                Guid.NewGuid(),
                "erik-pc",
                DateTimeOffset.UtcNow,
                WorkerTokens.OnlineSeconds,
                ["worker"],
                AgentCapacity,
                EffectiveTestSuiteCapacity: EffectiveTestSuiteCapacity));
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

        public Task<WorkerCommandView?> NextCommandAsync(
            IReadOnlyList<WorkerCommandLane>? availableLanes = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_commandGate)
            {
                var index = _pendingCommands.FindIndex(command =>
                    availableLanes is null ||
                    availableLanes.Contains(
                        WorkerCommandLanes.Resolve(command.Kind, command.PayloadJson)));
                if (index < 0)
                {
                    return Task.FromResult<WorkerCommandView?>(null);
                }

                var command = _pendingCommands[index];
                _pendingCommands.RemoveAt(index);
                _claimedCommands.Add(command.Id);
                return Task.FromResult<WorkerCommandView?>(command);
            }
        }

        /// <summary>How many completion calls fail transiently before one succeeds.</summary>
        public int RemainingCompletionFailures { get; set; }

        /// <summary>The exception a failing completion throws.</summary>
        public Exception CompletionFailure { get; set; } =
            new HttpRequestException("The connection was reset while posting the result.");

        /// <summary>Answer as a server that no longer has the command row (404/410).</summary>
        public bool CompletionReturnsNotFound { get; set; }

        /// <summary>How many completion calls the runtime actually made.</summary>
        public int CompletionAttempts { get; private set; }

        public async Task<WorkerCommandCompletionResult> CompleteCommandAsync(
            Guid commandId,
            WorkerCommandResultRequest result,
            CancellationToken cancellationToken = default)
        {
            CompletionAttempts++;
            if (RemainingCompletionFailures > 0)
            {
                RemainingCompletionFailures--;
                await Task.Yield();
                throw CompletionFailure;
            }

            if (CompletionReturnsNotFound)
            {
                return new WorkerCommandCompletionResult(
                    commandId,
                    WorkerCommandCompletionOutcome.NotFound,
                    null,
                    "The server no longer has a live command row for this result.");
            }

            var completion = _results.GetOrAdd(
                commandId,
                _ => new TaskCompletionSource<WorkerCommandResultRequest>(
                    TaskCreationOptions.RunContinuationsAsynchronously));
            completion.TrySetResult(result);
            return new WorkerCommandCompletionResult(
                commandId,
                WorkerCommandCompletionOutcome.Applied,
                result.Success
                    ? AgentAtrium.Core.Domain.WorkerCommandStatus.Completed
                    : AgentAtrium.Core.Domain.WorkerCommandStatus.Failed,
                result.Success ? null : result.Error);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoOpExecutor : IWorkerCommandExecutor
    {
        public Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default) =>
            Task.FromResult("null");
    }

    private sealed class CountingExecutor : IWorkerCommandExecutor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult("null");
        }
    }

    private sealed class HangingWaitExecutor : IWorkerCommandExecutor
    {
        public TaskCompletionSource WaitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When the runtime's execution deadline cancelled the hung wait.</summary>
        public DateTimeOffset? WaitCancelledAt { get; private set; }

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
                    WaitCancelledAt = DateTimeOffset.UtcNow;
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

    /// <summary>
    /// Blocks the OpenCode lane only, so a test can prove other lanes keep running while the run
    /// queue is saturated. Git commands complete immediately.
    /// </summary>
    private sealed class LaneAwareBlockingExecutor : IWorkerCommandExecutor
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _waiters = [];
        private readonly List<(int Count, TaskCompletionSource Completion)> _startWaiters = [];
        private bool _autoRelease;
        private int _started;

        public Task WaitForStartedAsync(int count)
        {
            lock (_gate)
            {
                if (_started >= count)
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startWaiters.Add((count, completion));
                return completion.Task;
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _autoRelease = true;
                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult();
                }

                _waiters.Clear();
            }
        }

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (WorkerCommandLanes.Resolve(kind, payloadJson) != WorkerCommandLane.OpenCode)
            {
                return kind == WorkerCommandKinds.GitResolveHandle
                    ? """{"path":"/work","branch":"feat/test","workerId":"4c0f9f5e-6a16-4fc6-9d5a-3b4b2c6f7a10"}"""
                    : "null";
            }

            TaskCompletionSource? waiter = null;
            lock (_gate)
            {
                _started++;
                for (var index = _startWaiters.Count - 1; index >= 0; index--)
                {
                    if (_startWaiters[index].Count <= _started)
                    {
                        _startWaiters[index].Completion.TrySetResult();
                        _startWaiters.RemoveAt(index);
                    }
                }

                if (!_autoRelease)
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                }
            }

            if (waiter is not null)
            {
                await waiter.Task.WaitAsync(cancellationToken);
            }

            return """{"id":"ses_lane","directory":"/work","title":"lane"}""";
        }
    }

    /// <summary>
    /// Blocks every command and tracks the OpenCode runs and full suites separately, so a test can
    /// prove the suite cap executes at most its configured width while four coding runs stay active.
    /// </summary>
    private sealed class LaneBlockingExecutor : IWorkerCommandExecutor
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _waiters = [];
        private readonly List<(int Count, TaskCompletionSource Completion)> _startWaiters = [];
        private bool _autoRelease;
        private int _started;
        private int _activeOpenCode;
        private int _maxActiveOpenCode;
        private int _activeSuites;
        private int _maxActiveSuites;
        private int _startedSuites;

        public int MaxActiveOpenCode
        {
            get { lock (_gate) { return _maxActiveOpenCode; } }
        }

        public int MaxActiveSuites
        {
            get { lock (_gate) { return _maxActiveSuites; } }
        }

        public int ActiveSuites
        {
            get { lock (_gate) { return _activeSuites; } }
        }

        public int StartedSuites
        {
            get { lock (_gate) { return _startedSuites; } }
        }

        public Task WaitForStartedAsync(int count)
        {
            lock (_gate)
            {
                if (_started >= count)
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startWaiters.Add((count, completion));
                return completion.Task;
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _autoRelease = true;
                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult();
                }

                _waiters.Clear();
            }
        }

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            var isSuite = kind == WorkerCommandKinds.CommandRun &&
                WorkerCommandLanes.IsFullTestSuitePayload(payloadJson);
            TaskCompletionSource? waiter = null;

            lock (_gate)
            {
                _started++;
                if (isSuite)
                {
                    _startedSuites++;
                    _activeSuites++;
                    _maxActiveSuites = Math.Max(_maxActiveSuites, _activeSuites);
                }
                else
                {
                    _activeOpenCode++;
                    _maxActiveOpenCode = Math.Max(_maxActiveOpenCode, _activeOpenCode);
                }

                for (var index = _startWaiters.Count - 1; index >= 0; index--)
                {
                    if (_startWaiters[index].Count <= _started)
                    {
                        _startWaiters[index].Completion.TrySetResult();
                        _startWaiters.RemoveAt(index);
                    }
                }

                if (!_autoRelease)
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                }
            }

            if (waiter is not null)
            {
                await waiter.Task.WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                if (isSuite)
                {
                    _activeSuites--;
                }
                else
                {
                    _activeOpenCode--;
                }
            }

            return isSuite
                ? """{"exitCode":0,"stdout":"suite passed","stderr":"","duration":"00:00:01","timedOut":false,"truncated":false}"""
                : """{"id":"ses_blocking","directory":"/work","title":"blocking"}""";
        }
    }

    private sealed class BlockingOpenCodeExecutor : IWorkerCommandExecutor
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _waiters = [];
        private readonly List<(int Count, TaskCompletionSource Completion)> _startWaiters = [];
        private bool _autoRelease;
        private int _active;
        private int _maxActive;
        private int _started;

        public int MaxActive
        {
            get
            {
                lock (_gate)
                {
                    return _maxActive;
                }
            }
        }

        public Task WaitForStartedAsync(int count)
        {
            lock (_gate)
            {
                if (_started >= count)
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startWaiters.Add((count, completion));
                return completion.Task;
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                _autoRelease = true;
                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult();
                }

                _waiters.Clear();
            }
        }

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? waiter = null;

            lock (_gate)
            {
                _started++;
                _active++;
                _maxActive = Math.Max(_maxActive, _active);

                for (var index = _startWaiters.Count - 1; index >= 0; index--)
                {
                    if (_startWaiters[index].Count <= _started)
                    {
                        _startWaiters[index].Completion.TrySetResult();
                        _startWaiters.RemoveAt(index);
                    }
                }

                if (!_autoRelease)
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(waiter);
                }
            }

            if (waiter is not null)
            {
                await waiter.Task.WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                _active--;
            }

            return """{"id":"ses_blocking","directory":"/work","title":"blocking"}""";
        }
    }

    /// <summary>
    /// A per-command gate for the OpenCode lane. It records how many commands have started and are
    /// active, and releases the current batch so a test can watch a lane drain and re-widen without
    /// cancelling anything.
    /// </summary>
    private sealed class GatedOpenCodeExecutor : IWorkerCommandExecutor
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _waiters = [];
        private readonly List<(int Count, TaskCompletionSource Completion)> _startWaiters = [];
        private int _started;
        private int _active;

        public int Started
        {
            get
            {
                lock (_gate)
                {
                    return _started;
                }
            }
        }

        public int Active
        {
            get
            {
                lock (_gate)
                {
                    return _active;
                }
            }
        }

        public Task WaitForStartedAsync(int count)
        {
            lock (_gate)
            {
                if (_started >= count)
                {
                    return Task.CompletedTask;
                }

                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startWaiters.Add((count, completion));
                return completion.Task;
            }
        }

        public void ReleaseAll()
        {
            TaskCompletionSource[] waiters;
            lock (_gate)
            {
                waiters = _waiters.ToArray();
                _waiters.Clear();
            }

            foreach (var waiter in waiters)
            {
                waiter.TrySetResult();
            }
        }

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (WorkerCommandLanes.Resolve(kind, payloadJson) != WorkerCommandLane.OpenCode)
            {
                return kind == WorkerCommandKinds.GitResolveHandle
                    ? """{"path":"/work","branch":"feat/test","workerId":"4c0f9f5e-6a16-4fc6-9d5a-3b4b2c6f7a10"}"""
                    : "null";
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _started++;
                _active++;
                _waiters.Add(waiter);
                for (var index = _startWaiters.Count - 1; index >= 0; index--)
                {
                    if (_startWaiters[index].Count <= _started)
                    {
                        _startWaiters[index].Completion.TrySetResult();
                        _startWaiters.RemoveAt(index);
                    }
                }
            }

            try
            {
                await waiter.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_gate)
                {
                    _active--;
                }
            }

            return """{"id":"ses_gated","directory":"/work","title":"gated"}""";
        }
    }

    /// <summary>
    /// Blocks the active run's create-session while immediately completing a reviewer command, so a
    /// test can prove the reviewer path does not share the run lane's only consumer.
    /// </summary>
    private sealed class ReviewerAwareExecutor : IWorkerCommandExecutor
    {
        private readonly TaskCompletionSource _releaseRun =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RunStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReviewStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseRun() => _releaseRun.TrySetResult();

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (WorkerCommandLanes.IsReviewerPayload(payloadJson))
            {
                ReviewStarted.TrySetResult();
                return """{"id":"ses_review","directory":"/work","title":"Review: active run"}""";
            }

            RunStarted.TrySetResult();
            await _releaseRun.Task.WaitAsync(cancellationToken);
            return """{"id":"ses_run","directory":"/work","title":"Active run"}""";
        }
    }

    /// <summary>
    /// Blocks the run and reviewer create-session calls while immediately completing a chat
    /// command, so a test can prove all three lanes have independent consumers.
    /// </summary>
    private sealed class ChatAwareExecutor : IWorkerCommandExecutor
    {
        private readonly TaskCompletionSource _releaseRun =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _releaseReview =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource RunStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReviewStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ChatStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseRun() => _releaseRun.TrySetResult();

        public void ReleaseReview() => _releaseReview.TrySetResult();

        public async Task<string> ExecuteAsync(
            string kind,
            string payloadJson,
            CancellationToken cancellationToken = default)
        {
            if (WorkerCommandLanes.IsChatPayload(payloadJson))
            {
                ChatStarted.TrySetResult();
                return """{"id":"ses_chat","directory":"/work","title":"Remediation"}""";
            }

            if (WorkerCommandLanes.IsReviewerPayload(payloadJson))
            {
                ReviewStarted.TrySetResult();
                await _releaseReview.Task.WaitAsync(cancellationToken);
                return """{"id":"ses_review","directory":"/work","title":"Review"}""";
            }

            RunStarted.TrySetResult();
            await _releaseRun.Task.WaitAsync(cancellationToken);
            return """{"id":"ses_run","directory":"/work","title":"Active run"}""";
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
