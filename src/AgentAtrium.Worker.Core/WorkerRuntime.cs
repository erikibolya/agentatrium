using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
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
/// next one, and it only asks for commands in lanes whose queue has room, so one full lane cannot
/// starve the others. Each execution has a deadline, so a hung command is cancelled and reported as
/// failed instead of wedging the worker or the server's waiter.
/// </summary>
public sealed class WorkerRuntime : IAsyncDisposable
{
    /// <summary>
    /// One command family and its consumers. The OpenCode lane follows the server's roster/cap
    /// report, so it can both grow and shrink; the other lanes keep their fixed width. A shrink only
    /// retires idle consumers: a consumer checks the target between commands, so an active command is
    /// never cancelled. The queue is bounded, and a claim is made only while the lane can accept the
    /// command, so a full lane never holds up the others.
    /// </summary>
    private sealed class LaneRuntime(
        WorkerCommandLane lane,
        Channel<WorkerCommandView> queue,
        int minimumConcurrency,
        int queueCapacity)
    {
        private readonly Channel<byte> _wake = Channel.CreateUnbounded<byte>(
            new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
        private int _deferredWrites;
        private int _consumers;
        private int _targetConsumers = minimumConcurrency;

        public WorkerCommandLane Lane { get; } = lane;

        public Channel<WorkerCommandView> Queue { get; } = queue;

        public int MinimumConcurrency { get; } = minimumConcurrency;

        public int QueueCapacity { get; } = queueCapacity;

        /// <summary>
        /// Consumers running now. It decreases only when a consumer is idle between commands, so the
        /// lane never drops below the commands actually executing.
        /// </summary>
        public int Consumers => Volatile.Read(ref _consumers);

        /// <summary>The width the latest server roster/cap report asks this lane to run.</summary>
        public int TargetConsumers
        {
            get => Volatile.Read(ref _targetConsumers);
            set => Volatile.Write(ref _targetConsumers, value);
        }

        /// <summary>
        /// True while the bounded queue has a free slot. A claimed command waiting in a deferred
        /// write counts against the same capacity, so an older server that ignores the lane hint
        /// cannot make the worker claim past the bound either.
        /// </summary>
        public bool HasQueueCapacity =>
            Queue.Reader.Count + Volatile.Read(ref _deferredWrites) < QueueCapacity;

        public void ReserveDeferredWrite() => Interlocked.Increment(ref _deferredWrites);

        public void ReleaseDeferredWrite() => Interlocked.Decrement(ref _deferredWrites);

        public void AddConsumer() => Interlocked.Increment(ref _consumers);

        public void RemoveConsumer()
        {
            while (true)
            {
                var current = Volatile.Read(ref _consumers);
                if (current == 0 ||
                    Interlocked.CompareExchange(ref _consumers, current - 1, current) == current)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Wakes every consumer currently waiting on the lane. A pulse only makes them re-check the
        /// target; it never cancels an execution in progress.
        /// </summary>
        public void Pulse()
        {
            if (_wake.Reader.Count == 0)
            {
                _wake.Writer.TryWrite(0);
            }
        }

        public Task<bool> WaitForWakeAsync(CancellationToken cancellationToken) =>
            _wake.Reader.WaitToReadAsync(cancellationToken).AsTask();

        public void DrainWake()
        {
            while (_wake.Reader.TryRead(out _))
            {
            }
        }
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

    // The ownership epoch the server compares against the commands it has marked Running. It is
    // regenerated on every StartAsync, so a restarted process cannot renew the previous process's
    // commands. The set holds commands claimed and not yet finished, including ones still waiting
    // in a lane queue, because those are owned by this instance and will execute.
    private Guid _workerInstanceId;
    private readonly ConcurrentDictionary<Guid, byte> _activeCommandIds = new();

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
        // Every runtime start is a new ownership epoch. A new instance id makes the server fail the
        // commands a previous process left Running instead of renewing them forever.
        _workerInstanceId = Guid.CreateVersion7();
        _activeCommandIds.Clear();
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
                // A lane that has no free queue slot is not offered to the server. The server then
                // claims the next Pending command in an available lane instead of blocking this
                // single loop on one full queue, and the skipped commands stay Pending.
                var availableLanes = AvailableLanes(lanes);
                if (availableLanes.Count == 0)
                {
                    await DelayAsync(_options.PollInterval, cancellationToken);
                    continue;
                }

                WorkerCommandView? command;
                try
                {
                    command = await client.NextCommandAsync(availableLanes, cancellationToken);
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

                // Ownership starts at the claim, before the lane handoff: a heartbeat that races
                // the queue must renew the command, not fail it as abandoned. The lane consumer
                // removes the id once the result is posted (or the command is cancelled).
                TrackCommand(command.Id);
                LaneRuntime lane;
                try
                {
                    var family = WorkerCommandLanes.Resolve(command.Kind, command.PayloadJson);
                    lane = lanes.First(candidate => candidate.Lane == family);
                }
                catch (Exception ex)
                {
                    EndCommandTracking(command.Id);
                    SetStatus(Status with
                    {
                        State = WorkerRuntimeState.Error,
                        Message = "A command lane could not be resolved; retrying.",
                        ActiveCommand = null,
                        LastError = ex.Message
                    });
                    await DelayAsync(_options.PollFailureDelay, cancellationToken);
                    continue;
                }

                if (lane.Queue.Writer.TryWrite(command))
                {
                    continue;
                }

                // The command was claimed but its lane filled up in the meantime (an older server
                // that ignores the lane hint, or a writer race). It must not block the claim loop
                // and it must not be failed: hand it to a deferred writer and let other lanes keep
                // claiming. The deferred slot counts against this lane's capacity.
                lane.ReserveDeferredWrite();
                _ = WriteDeferredAsync(lane, command, cancellationToken);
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

    private static List<WorkerCommandLane> AvailableLanes(IReadOnlyList<LaneRuntime> lanes)
    {
        var available = new List<WorkerCommandLane>(lanes.Count);
        foreach (var lane in lanes)
        {
            if (lane.HasQueueCapacity)
            {
                available.Add(lane.Lane);
            }
        }

        return available;
    }

    /// <summary>
    /// Queues a claimed command once its lane has room. The command stays in the heartbeat's active
    /// set while it waits, so its lease is renewed; shutdown simply abandons it to the server's
    /// lease handling instead of wedging the claim loop.
    /// </summary>
    private async Task WriteDeferredAsync(
        LaneRuntime lane,
        WorkerCommandView command,
        CancellationToken cancellationToken)
    {
        try
        {
            await lane.Queue.Writer.WriteAsync(command, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown; the server's lease expiry settles the claimed command.
        }
        catch (Exception ex)
        {
            SetStatus(Status with
            {
                State = WorkerRuntimeState.Online,
                Message = "A deferred command could not enter its lane; heartbeat continues.",
                ActiveCommand = null,
                LastError = ex.Message
            });
        }
        finally
        {
            lane.ReleaseDeferredWrite();
        }
    }

    private async Task RunLaneAsync(
        LaneRuntime lane,
        IWorkerApiClient client,
        IWorkerCommandExecutor executor,
        CancellationToken cancellationToken)
    {
        var retired = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // The target may have shrunk. Retiring here, between commands, means an execution
                // already in progress is always allowed to finish and post its result.
                if (TryRetireConsumer(lane))
                {
                    retired = true;
                    return;
                }

                WorkerCommandView? command;
                if (!lane.Queue.Reader.TryRead(out command))
                {
                    // Wait for either a command or a lane pulse. A pulse only makes us re-check the
                    // target; the queue read is not consumed when the pulse wins, so no command is
                    // lost when both complete together.
                    var read = lane.Queue.Reader
                        .WaitToReadAsync(cancellationToken)
                        .AsTask();
                    var wake = lane.WaitForWakeAsync(cancellationToken);
                    var first = await Task.WhenAny(read, wake).ConfigureAwait(false);
                    if (first != read)
                    {
                        Observe(read);
                        lane.DrainWake();
                        continue;
                    }

                    Observe(wake);
                    if (!await read.ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!lane.Queue.Reader.TryRead(out command))
                    {
                        // Another consumer took the item, or the channel has no item for this one.
                        continue;
                    }
                }

                if (command is null)
                {
                    continue;
                }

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
                finally
                {
                    // The result was posted (or the attempt failed, timed out or was cancelled).
                    // From here the server must not renew this command on our behalf.
                    EndCommandTracking(command.Id);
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
        finally
        {
            // A consumer can also end on channel completion or an unexpected lane error. Keep the
            // reported width honest; the next heartbeat restarts it if the target is still higher.
            if (!retired)
            {
                lock (_laneGate)
                {
                    lane.RemoveConsumer();
                }
            }
        }
    }

    /// <summary>
    /// Retires one consumer when the lane is above its target. The check and the decrement are
    /// serialized with <see cref="ApplyRosterCapacity"/>, so concurrent retiring consumers can never
    /// take the lane below the target or below the commands still executing.
    /// </summary>
    private bool TryRetireConsumer(LaneRuntime lane)
    {
        lock (_laneGate)
        {
            if (lane.Consumers <= lane.TargetConsumers)
            {
                return false;
            }

            lane.RemoveConsumer();
            return true;
        }
    }

    private async Task ProcessCommandAsync(
        WorkerCommandView command,
        IWorkerApiClient client,
        IWorkerCommandExecutor executor,
        CancellationToken runtimeToken)
    {
        var deadline = ResolveDeadline(command);

        // A claim is not a licence to mutate the checkout after the server's waiter gave up. The
        // command may have spent its whole budget in the poll or lane queue, so it is settled with a
        // terminal failure instead of being started late.
        if (deadline <= TimeSpan.Zero)
        {
            await CompleteExpiredAsync(client, command);
            return;
        }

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
            await CompleteAndReportAsync(
                client,
                command,
                new WorkerCommandResultRequest(true, result, null),
                "completed",
                "Command completed.",
                null);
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

    private Task CompleteFailureAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        string error) =>
        CompleteAndReportAsync(
            client,
            command,
            new WorkerCommandResultRequest(false, null, error),
            "failed",
            "Command failed; heartbeat continues.",
            error);

    private Task CompleteTimeoutAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        TimeSpan deadline)
    {
        var message =
            $"The worker command '{command.Kind}' timed out after {FormatDeadline(deadline)}.";
        return CompleteAndReportAsync(
            client,
            command,
            new WorkerCommandResultRequest(false, null, message),
            "timed out",
            "Command timed out; heartbeat continues.",
            message);
    }

    /// <summary>
    /// Settles a command whose remaining budget was already non-positive when its lane picked it
    /// up. It is never executed; the terminal failure releases the server waiter without touching
    /// the checkout.
    /// </summary>
    private Task CompleteExpiredAsync(IWorkerApiClient client, WorkerCommandView command)
    {
        var message = command.ExpiresAt is { } expires
            ? $"The worker command '{command.Kind}' expired at {expires:O} before the worker could start it."
            : $"The worker command '{command.Kind}' had no remaining budget when the worker claimed it.";
        return CompleteAndReportAsync(
            client,
            command,
            new WorkerCommandResultRequest(false, null, message),
            "expired",
            "Command expired before execution; heartbeat continues.",
            message);
    }

    /// <summary>
    /// Posts one result with a bounded, exponential retry for transport failures and 5xx/429. A
    /// terminal answer (applied, idempotent ack, retained failure or a different completed result)
    /// ends the attempt without a retry. The command stays in the heartbeat's active set while the
    /// retries run, so its lease cannot expire mid-post.
    /// </summary>
    private async Task CompleteAndReportAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        WorkerCommandResultRequest request,
        string localOutcome,
        string acceptedMessage,
        string? acceptedError)
    {
        try
        {
            var completion = await PostCompletionAsync(client, command, request);
            if (IsAcceptedCompletion(completion, request.Success))
            {
                EndCommand(command.Kind, acceptedMessage, acceptedError);
                return;
            }

            // The server already settled this command differently. Retrying cannot change a
            // terminal row, and showing the local success as posted would hide the discrepancy.
            EndCommand(
                command.Kind,
                completion.Outcome == WorkerCommandCompletionOutcome.NotFound
                    ? $"Command {localOutcome} locally, but the server no longer has a live command row."
                    : completion.Outcome == WorkerCommandCompletionOutcome.TooLarge
                        ? $"Command {localOutcome} locally, but the result was too large for the server and was not stored."
                        : $"Command {localOutcome} locally, but the server did not accept the result.",
                completion.Error ?? $"The server returned {completion.Outcome}.");
        }
        catch (CompletionPostException ex)
        {
            // This is the final, operator-visible log for a result that could not be delivered.
            // If it never arrives, the server settles the row from its own waiter/lease; the
            // command is not silently reported as successful.
            EndCommand(
                command.Kind,
                $"Command {localOutcome}, but the result could not be posted after {ex.Attempts} attempt(s).",
                ex.InnerException?.Message ?? ex.Message);
        }
    }

    private async Task<WorkerCommandCompletionResult> PostCompletionAsync(
        IWorkerApiClient client,
        WorkerCommandView command,
        WorkerCommandResultRequest request)
    {
        var attempts = Math.Max(1, _options.CompletionAttempts);
        var delay = NormalizeDelay(_options.CompletionRetryBaseDelay);
        var maxDelay = NormalizeDelay(_options.CompletionRetryMaxDelay);
        if (maxDelay < delay)
        {
            maxDelay = delay;
        }

        for (var attempt = 1; ; attempt++)
        {
            if (attempt > 1 && HasExpired(command))
            {
                // The absolute deadline passed while backing off. Posting again cannot help: the
                // server waiter has already settled or is about to settle the row.
                throw new CompletionPostException(
                    attempt - 1,
                    new TimeoutException(
                        $"The '{command.Kind}' result was not retried because the command expired at {command.ExpiresAt:O}."));
            }

            try
            {
                // CancellationToken.None is deliberate: a worker shutdown or a cancelled executor
                // must not swallow the result the server is waiting for.
                return await client.CompleteCommandAsync(command.Id, request, CancellationToken.None);
            }
            catch (Exception ex) when (attempt < attempts && IsTransientCompletionFailure(ex))
            {
                if (WouldRetryAfterExpiry(command, delay))
                {
                    throw new CompletionPostException(
                        attempt,
                        new TimeoutException(
                            $"The '{command.Kind}' result was not retried because the command expires at {command.ExpiresAt:O}.",
                            ex));
                }

                SetStatus(Status with
                {
                    LastError =
                        $"Posting the '{command.Kind}' result failed on attempt {attempt}/{attempts}; retrying in {delay.TotalMilliseconds:0} ms: {ex.Message}"
                });
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, CancellationToken.None);
                }

                delay = NextDelay(delay, maxDelay);
            }
            catch (Exception ex)
            {
                throw new CompletionPostException(attempt, ex);
            }
        }
    }

    private static bool HasExpired(WorkerCommandView command) =>
        command.ExpiresAt is { } expiresAt && DateTimeOffset.UtcNow >= expiresAt;

    /// <summary>
    /// True when sleeping for the retry backoff would reach or pass the command's absolute
    /// deadline. Retrying past it only races the server's own terminal write.
    /// </summary>
    private static bool WouldRetryAfterExpiry(WorkerCommandView command, TimeSpan delay)
    {
        if (command.ExpiresAt is not { } expiresAt)
        {
            return false;
        }

        return DateTimeOffset.UtcNow + NormalizeDelay(delay) >= expiresAt;
    }

    private static bool IsAcceptedCompletion(
        WorkerCommandCompletionResult completion,
        bool success) =>
        completion.Outcome == WorkerCommandCompletionOutcome.Applied ||
        (completion.Outcome == WorkerCommandCompletionOutcome.AlreadyCompleted && success) ||
        (completion.Outcome == WorkerCommandCompletionOutcome.AlreadyFailed && !success);

    private static bool IsTransientCompletionFailure(Exception exception) =>
        exception switch
        {
            WorkerApiException api =>
                api.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                (int)api.StatusCode >= 500,
            OperationCanceledException => true,
            HttpRequestException => true,
            IOException => true,
            JsonException => true,
            _ => false
        };

    private static TimeSpan NormalizeDelay(TimeSpan delay) =>
        delay < TimeSpan.Zero ? TimeSpan.Zero : delay;

    private static TimeSpan NextDelay(TimeSpan delay, TimeSpan maxDelay)
    {
        if (delay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var next = delay * 2;
        return next > maxDelay ? maxDelay : next;
    }

    /// <summary>A bounded result-post failure; <see cref="Attempts"/> is the final visible count.</summary>
    private sealed class CompletionPostException(int attempts, Exception inner)
        : Exception($"The result could not be posted after {attempts} attempt(s): {inner.Message}", inner)
    {
        public int Attempts { get; } = attempts;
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

        // The server persists one absolute deadline for the command. Capping the kind deadline by
        // it makes the worker cancel inside the server's waiter even when the claim was queued for
        // a long time; a zero result means there is no budget left to execute.
        deadline = WorkerCommandTimeouts.ClampToExpiry(
            deadline,
            command.ExpiresAt,
            DateTimeOffset.UtcNow,
            _options.ExpirySafetyMargin);

        return deadline > MaximumCommandDeadline ? MaximumCommandDeadline : deadline;
    }

    private static string FormatDeadline(TimeSpan deadline) =>
        deadline.TotalMinutes >= 1
            ? $"{deadline.TotalMinutes:0.##} minutes"
            : $"{deadline.TotalSeconds:0.##} seconds";

    private void TrackCommand(Guid commandId) => _activeCommandIds[commandId] = 0;

    private void EndCommandTracking(Guid commandId) => _activeCommandIds.TryRemove(commandId, out _);

    private Guid[] SnapshotActiveCommandIds() => _activeCommandIds.Keys.ToArray();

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

        // A stopped runtime no longer owns them; the next start is a new instance and the server
        // fails whatever the old process left Running.
        _activeCommandIds.Clear();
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
            // The server's agent capacity may be narrower than the machine's physical width. The
            // reported lane capacity is the worker's capability (used by boost planning), not the
            // currently throttled width, so a small roster cannot make the machine look tiny.
            var physicalRunLanes = Math.Max(_options.OpenCodeConcurrency, OpenCodeLaneWidth);
            // The suite report is the worker's configured default, not its current (possibly
            // server-throttled) lane width. Reporting the throttled width would feed an operator
            // override back as the fallback, so clearing the override could never restore the
            // worker default.
            var configuredTestSuites = _options.TestSuiteConcurrency;
            var request = new WorkerHeartbeatRequest(
                Environment.MachineName,
                RuntimeInformation.OSDescription,
                WorkerBuildInfo.AppVersion,
                repositories,
                config.PathMappings,
                hardware,
                WorkerBuildInfo.BuildCommit,
                Math.Clamp(config.HeartbeatSeconds, 1, 3600),
                physicalRunLanes + OpenCodeReviewLaneWidth + OpenCodeLiveLaneWidth,
                UpdateCapabilities(config),
                _workerInstanceId,
                SnapshotActiveCommandIds(),
                configuredTestSuites);

            var response = await client.HeartbeatAsync(request, cancellationToken);

            // A restarted worker proves the update only after the server accepted this heartbeat.
            // The applier keeps the previous build until this file carries the new commit.
            WorkerUpdateConfirmation.TryWrite(
                WorkerUpdateConfirmation.PathFromEnvironment(),
                WorkerBuildInfo.BuildCommit,
                DateTimeOffset.UtcNow);
            ApplyRosterCapacity(response.AgentCapacity);
            ApplyTestSuiteCapacity(
                response.EffectiveTestSuiteCapacity ?? _options.TestSuiteConcurrency);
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
        if (!OperatingSystem.IsWindows())
        {
            // The detached self-update applier is Windows-specific (WinExe swap and restart).
            // Linux/headless workers are deployed by the operator's publish script instead.
            return [WorkerCapabilities.Worker];
        }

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
            (WorkerCommandLane.TestSuite, options.TestSuiteConcurrency),
            (WorkerCommandLane.FileWrite, options.FileWriteConcurrency),
            (WorkerCommandLane.DesignRender, options.DesignRenderConcurrency),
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
                    // Writes normally come from the claim loop, but a deferred handoff (an older
                    // server that ignores the lane hint) can add another writer, so the channel
                    // must use its multi-writer synchronization.
                    SingleReader = false,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false
                });
            lanes.Add(new LaneRuntime(lane, queue, concurrency, options.LaneQueueCapacity));
        }

        return lanes;
    }

    /// <summary>
    /// The number of OpenCode run consumers running now. It follows the server's roster/cap report
    /// and can shrink after a cap reduction; a consumer only leaves between commands.
    /// </summary>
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

    /// <summary>
    /// The width of the separate full test/verify suite lane. It is independent of
    /// <see cref="OpenCodeLaneWidth"/>: the server's suite cap can lower it without reducing the
    /// number of coding runs.
    /// </summary>
    public int TestSuiteLaneWidth
    {
        get
        {
            var lanes = _lanes;
            return lanes?.FirstOrDefault(lane => lane.Lane == WorkerCommandLane.TestSuite)?.Consumers ?? 0;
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
            // Retired consumers leave completed tasks behind; drop them so a long-lived worker that
            // widens and narrows repeatedly does not accumulate task handles.
            _laneTasks.RemoveAll(task => task.IsCompleted);
            while (lane.Consumers < target && !cancellationToken.IsCancellationRequested)
            {
                lane.AddConsumer();
                _laneTasks.Add(RunLaneAsync(lane, client, executor, cancellationToken));
            }
        }
    }

    /// <summary>
    /// Applies the server's roster/cap report to the OpenCode lane. The report is authoritative in
    /// both directions: a larger roster/cap widens the lane, and a smaller one narrows it by retiring
    /// idle consumers. A consumer only retires between commands, so a shrink never kills an active
    /// command; new claims therefore respect the lower width as the excess consumers drain.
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

        var target = Math.Clamp(agentCapacity, 1, MaxOpenCodeLaneWidth);
        int consumers;
        int previousTarget;
        lock (_laneGate)
        {
            previousTarget = lane.TargetConsumers;
            lane.TargetConsumers = target;
            if (target > lane.Consumers)
            {
                StartLaneConsumers(lane, target, client, executor, cts.Token);
            }
            else if (target < lane.Consumers)
            {
                lane.Pulse();
            }

            consumers = lane.Consumers;
        }

        if (target == previousTarget)
        {
            return;
        }

        SetStatus(Status with
        {
            Message = target > previousTarget
                ? $"Widened the OpenCode lane to {target} for the {agentCapacity}-agent roster."
                : $"Narrowed the OpenCode lane target to {target} for the {agentCapacity}-agent roster; active commands finish first.",
            OpenCodeConcurrency = consumers
        });
    }

    /// <summary>
    /// Applies the server's full-suite cap to the suite lane. The cap is authoritative in both
    /// directions so an operator override takes effect without restarting the worker, but a shrink
    /// only retires idle consumers: a suite already building or testing finishes first. The coding
    /// lane is never touched here, so this cannot reduce run parallelism.
    /// </summary>
    private void ApplyTestSuiteCapacity(int suiteCapacity)
    {
        var cts = _cts;
        var client = _client;
        var executor = _executor;
        var lanes = _lanes;
        if (cts is null || cts.IsCancellationRequested || client is null || executor is null || lanes is null)
        {
            return;
        }

        var lane = lanes.FirstOrDefault(candidate => candidate.Lane == WorkerCommandLane.TestSuite);
        if (lane is null)
        {
            return;
        }

        var target = AgentAtrium.Core.Workers.WorkerTestSuiteCapacity.Clamp(suiteCapacity);
        lock (_laneGate)
        {
            lane.TargetConsumers = target;
            if (target > lane.Consumers)
            {
                StartLaneConsumers(lane, target, client, executor, cts.Token);
            }
            else if (target < lane.Consumers)
            {
                lane.Pulse();
            }
        }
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
