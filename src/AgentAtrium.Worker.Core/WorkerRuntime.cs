using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using AgentAtrium.Core.Workers;

namespace AgentAtrium.Worker.Core;

public enum WorkerRuntimeState
{
    Stopped,
    Starting,
    Online,
    Error
}

/// <summary>What the tray icon and settings window display.</summary>
public sealed record WorkerRuntimeStatus(
    WorkerRuntimeState State,
    string Message,
    Guid? WorkerId = null,
    string? WorkerName = null,
    IReadOnlyList<WorkerRepositoryInfo>? Repositories = null,
    DateTimeOffset? LastHeartbeatAt = null,
    string? LastError = null,
    string? ActiveCommand = null,
    int OpenCodeConcurrency = 0,
    string? HardwareSummary = null,
    int RecommendedSessionCapacity = 0,
    int EffectiveSessionCapacity = 0,
    string? BuildCommit = null,
    string? ExpectedBuildCommit = null,
    string BuildState = nameof(WorkerBuildState.Unknown))
{
    public bool IsOnline => State == WorkerRuntimeState.Online;

    public bool IsStaleBuild => BuildState == nameof(WorkerBuildState.Stale);
}

/// <summary>
/// The worker's heartbeat and command client. The poll loop claims commands continuously and hands
/// them to bounded per-family lanes; it never waits for a command to finish before claiming the
/// next one. Each execution has a deadline, so a hung command is cancelled and reported as failed
/// instead of wedging the worker or the server's waiter.
/// </summary>
public sealed class WorkerRuntime : IAsyncDisposable
{
    /// <summary>
    /// One command family and its consumers. The OpenCode lane can grow when the server reports a
    /// larger roster; the other lanes keep their fixed width.
    /// </summary>
    private sealed class LaneRuntime(
        WorkerCommandLane lane,
        Channel<WorkerCommandView> queue,
        int minimumConcurrency)
    {
        public WorkerCommandLane Lane { get; } = lane;

        public Channel<WorkerCommandView> Queue { get; } = queue;

        public int MinimumConcurrency { get; } = minimumConcurrency;

        /// <summary>Consumers started so far. Never decreases, so a hire only ever adds slots.</summary>
        public int Consumers { get; set; }
    }

    /// <summary>The upper bound on OpenCode consumers a roster can add to one worker.</summary>
    public const int MaxOpenCodeLaneWidth = 64;

    private static readonly TimeSpan MaximumCommandDeadline =
        TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly Func<WorkerConfig, IWorkerApiClient> _clientFactory;
    private readonly Func<WorkerConfig, IWorkerCommandExecutor>? _executorFactory;
    private readonly WorkerCommandRuntimeOptions _defaultOptions;
    private WorkerCommandRuntimeOptions _options;
    private readonly SemaphoreSlim _beatGate = new(1, 1);
    private readonly object _statusGate = new();
    private readonly object _activeGate = new();
    private readonly object _laneGate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Task? _commandLoop;
    private List<Task> _laneTasks = [];
    private IReadOnlyList<LaneRuntime>? _lanes;
    private IWorkerApiClient? _client;
    private IWorkerCommandExecutor? _executor;
    private WorkerConfig? _config;
    private Task? _hardwareLoop;
    private volatile WorkerHardwareProfile? _hardware;
    private int _activeCommands;
    private bool _acceptStatus;
    private bool _cleanupDeferred;

    public WorkerRuntime(
        Func<WorkerConfig, IWorkerApiClient>? clientFactory = null,
        Func<WorkerConfig, IWorkerCommandExecutor>? executorFactory = null,
        WorkerCommandRuntimeOptions? options = null)
    {
        _clientFactory = clientFactory ?? WorkerApiClient.Create;
        _executorFactory = executorFactory;
        _defaultOptions = options ?? WorkerCommandRuntimeOptions.Default;
        _options = _defaultOptions;
        Status = new WorkerRuntimeStatus(WorkerRuntimeState.Stopped, "Not connected.");
    }

    public event Action<WorkerRuntimeStatus>? StatusChanged;

    /// <summary>
    /// Raised after a successful <c>worker.update</c> command result is posted. The host stops the
    /// process so the waiting detached applier can swap the staged build; the server already owns
    /// the idle gate, so no run can be lost by this restart.
    /// </summary>
    public event Action? RestartRequested;

    public WorkerRuntimeStatus Status { get; private set; }

    public async Task StartAsync(
        WorkerConfig config,
        WorkerCommandRuntimeOptions? runtimeOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await StopAsync();
        // A host can hand over per-start options (for example the saved lane width); the
        // constructor options remain the fallback for tests and embedded runtimes.
        _options = runtimeOptions ?? _defaultOptions;
        _acceptStatus = true;
        _config = config.Clone();

        if (!config.IsConfigured)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "Server URL, worker token and repository root are required.",
                LastError: "Configuration is incomplete."));
            return;
        }

        if (!Directory.Exists(config.RepoRoot))
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                $"Repository root '{config.RepoRoot}' does not exist.",
                LastError: "Repository root is missing."));
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IReadOnlyList<LaneRuntime> lanes;
        try
        {
            _client = _clientFactory(_config)
                ?? throw new InvalidOperationException("The worker client factory returned null.");
            _executor = _executorFactory is null
                ? new WorkerCommandDispatcher(_config)
                : _executorFactory(_config)
                    ?? throw new InvalidOperationException("The worker executor factory returned null.");
            lanes = CreateLanes(_options);
        }
        catch (Exception ex)
        {
            DisposeStartedResources();
            _cts.Dispose();
            _cts = null;
            _config = null;
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The worker client could not be created.",
                LastError: ex.Message));
            return;
        }

        _lanes = lanes;
        var token = _cts.Token;
        foreach (var lane in lanes)
        {
            StartLaneConsumers(lane, lane.MinimumConcurrency, _client, _executor, token);
        }

        // The initial probe is bounded (the only external call is a short GPU query), and the
        // periodic refresh runs off the heartbeat path so no heartbeat ever waits on hardware.
        _hardware = await ProbeHardwareSafeAsync(token);

        SetStatus(new WorkerRuntimeStatus(
            WorkerRuntimeState.Starting,
            "Connecting to the Atrium server…",
            Repositories: RepoScanner.Scan(_config.RepoRoot),
            OpenCodeConcurrency: OpenCodeLaneWidth,
            HardwareSummary: DescribeHardware(_hardware)));

        _loop = RunAsync(token);
        _commandLoop = RunCommandsAsync(_client, lanes, token);
        _hardwareLoop = RunHardwareProbeLoopAsync(token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var loop = _loop;
        var commandLoop = _commandLoop;
        var hardwareLoop = _hardwareLoop;
        List<Task> laneTasks;
        lock (_laneGate)
        {
            laneTasks = _laneTasks;
            _laneTasks = [];
        }

        var client = _client;
        var executor = _executor;

        _cts = null;
        _loop = null;
        _commandLoop = null;
        _hardwareLoop = null;
        _lanes = null;
        _client = null;
        _executor = null;
        _config = null;
        ResetActiveCommands();
        lock (_statusGate)
        {
            _acceptStatus = false;
        }

        if (cts is not null)
        {
            await cts.CancelAsync();

            var tasks = new List<Task>(laneTasks.Count + 3);
            if (loop is not null)
            {
                tasks.Add(loop);
            }

            if (commandLoop is not null)
            {
                tasks.Add(commandLoop);
            }

            if (hardwareLoop is not null)
            {
                tasks.Add(hardwareLoop);
            }

            tasks.AddRange(laneTasks);

            if (tasks.Count == 0)
            {
                _cleanupDeferred = false;
                cts.Dispose();
                DisposeClientAndExecutor(client, executor);
            }
            else
            {
                var all = Task.WhenAll(tasks);
                bool finished;
                using (var timeoutCts = new CancellationTokenSource())
                {
                    var timeout = _options.ShutdownTimeout <= TimeSpan.Zero
                        ? Timeout.InfiniteTimeSpan
                        : _options.ShutdownTimeout;
                    var delay = timeout == Timeout.InfiniteTimeSpan
                        ? Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token)
                        : Task.Delay(timeout, timeoutCts.Token);
                    var completed = await Task.WhenAny(all, delay);
                    finished = completed == all;
                    timeoutCts.Cancel();
                }

                _cleanupDeferred = !finished;
                if (finished)
                {
                    try
                    {
                        await all;
                    }
                    catch (Exception)
                    {
                        // Lane and poll failures are already reflected in the status.
                    }

                    cts.Dispose();
                    DisposeClientAndExecutor(client, executor);
                }
                else
                {
                    // A wedged executor must not hang the tray. Observe the abandoned work and
                    // release its resources once it finally ends.
                    Observe(all);
                    _ = all.ContinueWith(
                        _ =>
                        {
                            cts.Dispose();
                            DisposeClientAndExecutor(client, executor);
                            _cleanupDeferred = false;
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
        else
        {
            // Never clear a pending deferred cleanup: a second stop must not dispose the gate
            // while an abandoned loop may still use it.
            DisposeClientAndExecutor(client, executor);
        }

        SetStatus(new WorkerRuntimeStatus(WorkerRuntimeState.Stopped, "Stopped."), force: true);
    }

    /// <summary>Send one heartbeat now; used by the tray's "Send heartbeat" action.</summary>
    public async Task HeartbeatNowAsync(CancellationToken cancellationToken = default)
    {
        if (_client is null || _config is null)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The worker is not started.",
                LastError: "Not started."));
            return;
        }

        await BeatAsync(_client, _config, cancellationToken);
    }

    private async Task RunCommandsAsync(
        IWorkerApiClient client,
        IReadOnlyList<LaneRuntime> lanes,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                WorkerCommandView? command;
                try
                {
                    command = await client.NextCommandAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus(Status with
                    {
                        State = WorkerRuntimeState.Error,
                        Message = "The command poll failed; retrying.",
                        ActiveCommand = null,
                        LastError = ex.Message
                    });
                    await DelayAsync(_options.PollFailureDelay, cancellationToken);
                    continue;
                }

                if (command is null)
                {
                    await DelayAsync(_options.PollInterval, cancellationToken);
                    continue;
                }

                var family = WorkerCommandLanes.Resolve(command.Kind, command.PayloadJson);
                var lane = lanes.First(candidate => candidate.Lane == family);
                try
                {
                    // A bounded queue is backpressure, not execution: the loop keeps claiming as
                    // long as this lane has room, independent of how long its commands run.
                    await lane.Queue.Writer.WriteAsync(command, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus(Status with
                    {
                        State = WorkerRuntimeState.Error,
                        Message = "A command lane rejected work; retrying.",
                        ActiveCommand = null,
                        LastError = ex.Message
                    });
                    await DelayAsync(_options.PollFailureDelay, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            SetStatus(Status with
            {
                State = WorkerRuntimeState.Error,
                Message = "The command loop stopped unexpectedly.",
                ActiveCommand = null,
                LastError = ex.Message
            });
        }
    }

    private async Task RunLaneAsync(
        LaneRuntime lane,
        IWorkerApiClient client,
        IWorkerCommandExecutor executor,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var command in lane.Queue.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await ProcessCommandAsync(command, client, executor, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus(Status with
                    {
                        State = WorkerRuntimeState.Online,
                        Message = $"The {lane.Lane} lane recovered from an error; heartbeat continues.",
                        ActiveCommand = null,
                        LastError = ex.Message
                    });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            SetStatus(Status with
            {
                State = WorkerRuntimeState.Online,
                Message = $"The {lane.Lane} lane stopped; heartbeat continues.",
                ActiveCommand = null,
                LastError = ex.Message
            });
        }
    }

    private async Task ProcessCommandAsync(
        WorkerCommandView command,
        IWorkerApiClient client,
        IWorkerCommandExecutor executor,
        CancellationToken runtimeToken)
    {
        var deadline = ResolveDeadline(command);
        var commandCts = CancellationTokenSource.CreateLinkedTokenSource(runtimeToken);
        Task<string>? execution = null;
        var abandoned = false;
        var counted = false;

        try
        {
            commandCts.CancelAfter(deadline);
            BeginCommand(command.Kind);
            counted = true;

            execution = executor.ExecuteAsync(command.Kind, command.PayloadJson, commandCts.Token);
            var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, commandCts.Token);
            var completed = await Task.WhenAny(execution, cancellation);

            if (completed == execution)
            {
                string result;
                try
                {
                    result = await execution;
                }
                catch (OperationCanceledException) when (runtimeToken.IsCancellationRequested)
                {
                    EndCommand(command.Kind, "The worker stopped while a command was running.", null);
                    counted = false;
                    return;
                }
                catch (OperationCanceledException) when (commandCts.IsCancellationRequested)
                {
                    await CompleteTimeoutAsync(client, command, deadline);
                    counted = false;
                    return;
                }
                catch (Exception ex)
                {
                    await CompleteFailureAsync(client, command, WorkerCommandErrors.Encode(ex));
                    counted = false;
                    return;
                }

                await CompleteSuccessAsync(client, command, result);
                counted = false;
                return;
            }

            var finished = await WaitForCancellationAsync(execution, _options.ExecutorAbandonGrace);
            if (!finished)
            {
                abandoned = true;
                Observe(execution);
            }

            if (runtimeToken.IsCancellationRequested)
            {
                // Shutdown: the server expires the lease instead of waiting for a result.
                EndCommand(command.Kind, "The worker stopped while a command was running.", null);
                counted = false;
                return;
            }

            await CompleteTimeoutAsync(client, command, deadline);
            counted = false;
        }
        catch (OperationCanceledException) when (runtimeToken.IsCancellationRequested)
        {
            if (counted)
            {
                EndCommand(command.Kind, "The worker stopped while a command was running.", null);
            }
        }
        catch (OperationCanceledException) when (commandCts.IsCancellationRequested)
        {
            await CompleteTimeoutAsync(client, command, deadline);
            counted = false;
        }
        catch (Exception ex)
        {
            if (!runtimeToken.IsCancellationRequested)
            {
                await CompleteFailureAsync(client, command, WorkerCommandErrors.Encode(ex));
                counted = false;
            }
        }
        finally
        {
            if (abandoned)
            {
                var task = execution ?? Task.CompletedTask;
                _ = task.ContinueWith(
                    _ => commandCts.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                commandCts.Dispose();
            }
        }
    }

    private async Task CompleteSuccessAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        string result)
    {
        try
        {
            await client.CompleteCommandAsync(
                command.Id,
                new WorkerCommandResultRequest(true, result, null),
                CancellationToken.None);
            EndCommand(command.Kind, "Command completed.", null);
        }
        catch (Exception ex)
        {
            // Never let a result-post failure stop the worker or hide the completed command.
            EndCommand(
                command.Kind,
                "Command completed but the result could not be posted.",
                ex.Message);
        }
        finally
        {
            if (string.Equals(command.Kind, WorkerCommandKinds.WorkerUpdate, StringComparison.Ordinal))
            {
                // The staged build is ready and the applier is waiting. Stop this process so the
                // applier can replace it; a result-post failure must not leave the update staged
                // forever.
                RestartRequested?.Invoke();
            }
        }
    }

    private async Task CompleteFailureAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        string error)
    {
        try
        {
            await client.CompleteCommandAsync(
                command.Id,
                new WorkerCommandResultRequest(false, null, error),
                CancellationToken.None);
            EndCommand(command.Kind, "Command failed; heartbeat continues.", error);
        }
        catch (Exception ex)
        {
            EndCommand(
                command.Kind,
                "Command failed and the result could not be posted.",
                ex.Message);
        }
    }

    private async Task CompleteTimeoutAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        TimeSpan deadline)
    {
        var message =
            $"The worker command '{command.Kind}' timed out after {FormatDeadline(deadline)}.";
        try
        {
            // The runtime token is deliberately not used: the server must see the timeout even
            // while the worker is shutting down or the executor ignored cancellation.
            await client.CompleteCommandAsync(
                command.Id,
                new WorkerCommandResultRequest(false, null, message),
                CancellationToken.None);
            EndCommand(command.Kind, "Command timed out; heartbeat continues.", message);
        }
        catch (Exception ex)
        {
            EndCommand(
                command.Kind,
                "Command timed out and the result could not be posted.",
                ex.Message);
        }
    }

    private static async Task<bool> WaitForCancellationAsync(Task execution, TimeSpan grace)
    {
        if (execution.IsCompleted)
        {
            ObserveFailure(execution);
            return true;
        }

        if (grace < TimeSpan.Zero)
        {
            grace = TimeSpan.Zero;
        }

        using var delayCts = new CancellationTokenSource();
        var delay = Task.Delay(grace, delayCts.Token);
        var completed = await Task.WhenAny(execution, delay);
        delayCts.Cancel();
        if (completed != execution)
        {
            return false;
        }

        ObserveFailure(execution);
        return true;
    }

    private TimeSpan ResolveDeadline(WorkerCommandView command)
    {
        TimeSpan deadline;
        try
        {
            deadline = _options.DeadlineResolver(command.Kind, command.PayloadJson);
        }
        catch (Exception)
        {
            deadline = WorkerCommandTimeouts.Default;
        }

        if (deadline <= TimeSpan.Zero || deadline == Timeout.InfiniteTimeSpan)
        {
            deadline = WorkerCommandTimeouts.Default;
        }

        return deadline > MaximumCommandDeadline ? MaximumCommandDeadline : deadline;
    }

    private static string FormatDeadline(TimeSpan deadline) =>
        deadline.TotalMinutes >= 1
            ? $"{deadline.TotalMinutes:0.##} minutes"
            : $"{deadline.TotalSeconds:0.##} seconds";

    private void BeginCommand(string kind)
    {
        int count;
        lock (_activeGate)
        {
            count = ++_activeCommands;
        }

        SetStatus(Status with
        {
            State = WorkerRuntimeState.Online,
            Message = count > 1
                ? $"Running {kind} ({count} commands)."
                : $"Running {kind}.",
            ActiveCommand = kind,
            LastError = null
        });
    }

    private void EndCommand(string kind, string message, string? lastError)
    {
        int count;
        lock (_activeGate)
        {
            _activeCommands = Math.Max(0, _activeCommands - 1);
            count = _activeCommands;
        }

        SetStatus(Status with
        {
            State = WorkerRuntimeState.Online,
            Message = message,
            ActiveCommand = count == 0 ? null : kind,
            LastError = lastError
        });
    }

    private void ResetActiveCommands()
    {
        lock (_activeGate)
        {
            _activeCommands = 0;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_config?.HeartbeatSeconds ?? 30, 5, 3600));
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (_client is { } client && _config is { } config)
                {
                    await BeatAsync(client, config, cancellationToken);
                }

                if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "The heartbeat loop stopped unexpectedly.",
                LastError: ex.Message));
        }
    }

    private async Task BeatAsync(
        IWorkerApiClient client,
        WorkerConfig config,
        CancellationToken cancellationToken)
    {
        await _beatGate.WaitAsync(cancellationToken);
        try
        {
            var repositories = RepoScanner.Scan(config.RepoRoot);
            var hardware = _hardware;
            var request = new WorkerHeartbeatRequest(
                Environment.MachineName,
                RuntimeInformation.OSDescription,
                WorkerBuildInfo.AppVersion,
                repositories,
                config.PathMappings,
                hardware,
                WorkerBuildInfo.BuildCommit,
                Math.Clamp(config.HeartbeatSeconds, 1, 3600),
                OpenCodeLaneWidth + OpenCodeReviewLaneWidth + OpenCodeLiveLaneWidth,
                UpdateCapabilities(config));

            var response = await client.HeartbeatAsync(request, cancellationToken);

            // A restarted worker proves the update only after the server accepted this heartbeat.
            // The applier keeps the previous build until this file carries the new commit.
            WorkerUpdateConfirmation.TryWrite(
                WorkerUpdateConfirmation.PathFromEnvironment(),
                WorkerBuildInfo.BuildCommit,
                DateTimeOffset.UtcNow);
            ApplyRosterCapacity(response.AgentCapacity);
            var effective = response.EffectiveSessionCapacity ?? 0;
            var recommended = response.RecommendedSessionCapacity ?? 0;
            var capText = effective > 0 ? $", cap {effective} session(s)" : string.Empty;
            var buildState = WorkerBuildDrift.Classify(
                response.ExpectedBuildCommit,
                WorkerBuildInfo.BuildCommit);
            var buildText = buildState == WorkerBuildState.Stale
                ? $", build {WorkerBuildInfo.BuildCommit} differs from expected {response.ExpectedBuildCommit}"
                : string.Empty;
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Online,
                $"Connected as {response.Name} · {OpenCodeLaneWidth} OpenCode lanes + {OpenCodeReviewLaneWidth} reviewer{capText}{buildText}.",
                response.WorkerId,
                response.Name,
                repositories,
                DateTimeOffset.UtcNow,
                ActiveCommand: Status.ActiveCommand,
                HardwareSummary: DescribeHardware(hardware),
                RecommendedSessionCapacity: recommended,
                EffectiveSessionCapacity: effective,
                BuildCommit: WorkerBuildInfo.BuildCommit,
                ExpectedBuildCommit: response.ExpectedBuildCommit,
                BuildState: buildState.ToString()));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetStatus(new WorkerRuntimeStatus(
                WorkerRuntimeState.Error,
                "Heartbeat failed; retrying.",
                _config?.Token is null ? null : Status.WorkerId,
                Status.WorkerName,
                Status.Repositories,
                Status.LastHeartbeatAt,
                ex.Message,
                Status.ActiveCommand));
        }
        finally
        {
            _beatGate.Release();
        }
    }

    /// <summary>
    /// The worker advertises the update capability only when it can resolve its own AgentAtrium
    /// source checkout. The platform then refuses a doomed update with a typed reason instead of
    /// queueing a command that would fail after the operator clicked it.
    /// </summary>
    private static IReadOnlyList<string> UpdateCapabilities(WorkerConfig config)
    {
        try
        {
            var source = WorkerUpdateSource.Resolve(
                config.UpdateSourcePath,
                config.ResolveInstallDirectory());
            return source is null
                ? [WorkerCapabilities.Worker]
                : [WorkerCapabilities.Worker, WorkerCapabilities.WorkerUpdate];
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            // A bad update path must not take presence down; the worker simply cannot self-update.
            return [WorkerCapabilities.Worker];
        }
    }

    private static List<LaneRuntime> CreateLanes(WorkerCommandRuntimeOptions options)
    {
        if (options.LaneQueueCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.LaneQueueCapacity,
                "The lane queue capacity must be positive.");
        }

        var definitions = new (WorkerCommandLane Lane, int Concurrency)[]
        {
            (WorkerCommandLane.OpenCode, options.OpenCodeConcurrency),
            (WorkerCommandLane.OpenCodeReview, options.OpenCodeReviewConcurrency),
            (WorkerCommandLane.OpenCodeLive, options.OpenCodeLiveConcurrency),
            (WorkerCommandLane.OpenCodeChat, options.OpenCodeChatConcurrency),
            (WorkerCommandLane.Git, options.GitConcurrency),
            (WorkerCommandLane.CommandRun, options.CommandRunConcurrency),
            (WorkerCommandLane.FileWrite, options.FileWriteConcurrency),
            (WorkerCommandLane.WorkerUpdate, options.WorkerUpdateConcurrency)
        };

        var lanes = new List<LaneRuntime>(definitions.Length);
        foreach (var (lane, concurrency) in definitions)
        {
            if (concurrency <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    concurrency,
                    $"The {lane} lane concurrency must be positive.");
            }

            var queue = Channel.CreateBounded<WorkerCommandView>(
                new BoundedChannelOptions(options.LaneQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    // The OpenCode lane can grow after a heartbeat reports a larger roster, so a
                    // lane is never a single-reader channel even when it starts with one consumer.
                    SingleReader = false,
                    SingleWriter = true,
                    AllowSynchronousContinuations = false
                });
            lanes.Add(new LaneRuntime(lane, queue, concurrency));
        }

        return lanes;
    }

    /// <summary>The number of consumers currently running on the OpenCode run lane.</summary>
    public int OpenCodeLaneWidth
    {
        get
        {
            var lanes = _lanes;
            return lanes?.FirstOrDefault(lane => lane.Lane == WorkerCommandLane.OpenCode)?.Consumers ?? 0;
        }
    }

    /// <summary>The reserved reviewer/QA consumers. They never run builder commands.</summary>
    public int OpenCodeReviewLaneWidth
    {
        get
        {
            var lanes = _lanes;
            return lanes?.FirstOrDefault(lane => lane.Lane == WorkerCommandLane.OpenCodeReview)?.Consumers ?? 0;
        }
    }

    /// <summary>The live-state consumers. They read a running session beside the run lane.</summary>
    public int OpenCodeLiveLaneWidth
    {
        get
        {
            var lanes = _lanes;
            return lanes?.FirstOrDefault(lane => lane.Lane == WorkerCommandLane.OpenCodeLive)?.Consumers ?? 0;
        }
    }

    /// <summary>Starts consumers until the lane has <paramref name="target"/> of them.</summary>
    private void StartLaneConsumers(
        LaneRuntime lane,
        int target,
        IWorkerApiClient client,
        IWorkerCommandExecutor executor,
        CancellationToken cancellationToken)
    {
        lock (_laneGate)
        {
            while (lane.Consumers < target && !cancellationToken.IsCancellationRequested)
            {
                lane.Consumers++;
                _laneTasks.Add(RunLaneAsync(lane, client, executor, cancellationToken));
            }
        }
    }

    /// <summary>
    /// Widens the OpenCode lane to the server's roster total. The configured width is a floor: a
    /// worker may run more sessions than a small roster, but never fewer than the number of agents
    /// that may be in flight. Widening happens on heartbeat, so a hire does not need a restart.
    /// </summary>
    private void ApplyRosterCapacity(int agentCapacity)
    {
        var cts = _cts;
        var client = _client;
        var executor = _executor;
        var lanes = _lanes;
        if (cts is null || cts.IsCancellationRequested || client is null || executor is null || lanes is null)
        {
            return;
        }

        var lane = lanes.FirstOrDefault(candidate => candidate.Lane == WorkerCommandLane.OpenCode);
        if (lane is null)
        {
            return;
        }

        var target = Math.Clamp(
            Math.Max(lane.MinimumConcurrency, agentCapacity),
            1,
            MaxOpenCodeLaneWidth);
        if (target <= lane.Consumers)
        {
            return;
        }

        StartLaneConsumers(lane, target, client, executor, cts.Token);
        SetStatus(Status with
        {
            Message = $"Widened the OpenCode lane to {lane.Consumers} for the {agentCapacity}-agent roster.",
            OpenCodeConcurrency = lane.Consumers
        });
    }

    private async Task RunHardwareProbeLoopAsync(CancellationToken cancellationToken)
    {
        var interval = _options.HardwareRefreshInterval;
        if (interval <= TimeSpan.Zero)
        {
            interval = WorkerCommandRuntimeOptions.DefaultHardwareRefreshInterval;
        }

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                _hardware = await ProbeHardwareSafeAsync(cancellationToken);
                SetStatus(Status with { HardwareSummary = DescribeHardware(_hardware) });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            SetStatus(Status with
            {
                State = WorkerRuntimeState.Online,
                Message = "The hardware probe loop stopped; heartbeats keep the last profile.",
                LastError = ex.Message
            });
        }
    }

    /// <summary>
    /// Runs the probe with a guard: hardware discovery is telemetry, so a failure must never take
    /// the worker offline or block a heartbeat.
    /// </summary>
    private static async Task<WorkerHardwareProfile?> ProbeHardwareSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await WorkerHardwareProbe.ProbeAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? DescribeHardware(WorkerHardwareProfile? hardware)
    {
        if (hardware is null)
        {
            return null;
        }

        var physical = hardware.PhysicalCores?.ToString() ?? "?";
        var text = $"{hardware.LogicalCores} logical / {physical} physical · "
            + $"{WorkerHardwareCapacity.FormatBytes(hardware.TotalRamBytes)} RAM";
        if (hardware.GpuDetected)
        {
            text += $" · {hardware.GpuName} {WorkerHardwareCapacity.FormatBytes(hardware.GpuVramBytes ?? 0)}";
        }

        return text;
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        await Task.Delay(delay, cancellationToken);
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveFailure(Task task)
    {
        if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }

    private void SetStatus(WorkerRuntimeStatus status, bool force = false)
    {
        if (status.OpenCodeConcurrency == 0)
        {
            var width = OpenCodeLaneWidth;
            if (width > 0)
            {
                status = status with { OpenCodeConcurrency = width };
            }
        }

        Action<WorkerRuntimeStatus>? handler;
        lock (_statusGate)
        {
            if (!force && !_acceptStatus)
            {
                return;
            }

            Status = status;
            handler = StatusChanged;
        }

        handler?.Invoke(status);
    }

    private static void DisposeClientAndExecutor(
        IWorkerApiClient? client,
        IWorkerCommandExecutor? executor)
    {
        (executor as IDisposable)?.Dispose();
        client?.Dispose();
    }

    private void DisposeStartedResources()
    {
        DisposeClientAndExecutor(_client, _executor);
        _client = null;
        _executor = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (!_cleanupDeferred)
        {
            _beatGate.Dispose();
        }
    }
}
