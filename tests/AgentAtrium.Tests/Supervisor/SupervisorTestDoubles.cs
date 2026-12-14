using System.Threading.Channels;
using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Localization;
using AgentAtrium.Core.Queue;
using AgentAtrium.Core.Runs;
using AgentAtrium.Supervisor;

namespace AgentAtrium.Tests.Supervisor;

/// <summary>
/// Deterministic clock for supervisor tests. Tests advance it explicitly, and timers created by
/// the worker (through <see cref="TimeProvider.CreateTimer"/>) fire only when the clock advances,
/// so loop and worker tests never sleep.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(int Count, TaskCompletionSource Completion)> _timerWaiters = [];
    private readonly TaskCompletionSource _timerCreated =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _utcNow;
    private int _timerCount;

    public ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    /// <summary>
    /// Completes when a timer is created. <c>BackgroundService.StartAsync</c> runs
    /// <c>ExecuteAsync</c> through <c>Task.Run</c>, so a test must wait for the worker's timer before
    /// advancing the clock; otherwise the timer would be armed after the advance.
    /// </summary>
    public Task WaitForTimerAsync() => _timerCreated.Task;

    /// <summary>
    /// Completes when at least <paramref name="count"/> timers have been created. The worker arms
    /// one poll timer and one recovery timer; tests that advance the clock must wait for both so the
    /// recovery timer's due time is computed from the clock value the test expects.
    /// </summary>
    public Task WaitForTimersAsync(int count)
    {
        lock (_gate)
        {
            if (_timerCount >= count)
            {
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _timerWaiters.Add((count, completion));
            return completion.Task;
        }
    }

    /// <summary>How many timers have been created, including timers that already fired.</summary>
    public int TimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timerCount;
            }
        }
    }

    public DateTimeOffset UtcNow
    {
        get
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        set
        {
            lock (_gate)
            {
                _utcNow = value;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _utcNow;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            _timers.Add(timer);
            _timerCount++;
            _timerCreated.TrySetResult();
            CompleteTimerWaiters();
            return timer;
        }
    }

    private void CompleteTimerWaiters()
    {
        for (var index = _timerWaiters.Count - 1; index >= 0; index--)
        {
            if (_timerWaiters[index].Count <= _timerCount)
            {
                _timerWaiters[index].Completion.TrySetResult();
                _timerWaiters.RemoveAt(index);
            }
        }
    }

    /// <summary>Advances the clock and fires every timer that became due, oldest first.</summary>
    public void Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _utcNow += by;
        }

        while (true)
        {
            ManualTimer? timer;
            lock (_gate)
            {
                timer = _timers
                    .Where(candidate => candidate.IsDue(_utcNow))
                    .OrderBy(candidate => candidate.DueAt)
                    .FirstOrDefault();
                timer?.Reschedule();
            }

            if (timer is null)
            {
                return;
            }

            timer.Fire();
        }
    }

    private sealed class ManualTimer(
        ManualTimeProvider owner,
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period) : ITimer
    {
        private DateTimeOffset? _dueAt = dueTime == Timeout.InfiniteTimeSpan
            ? null
            : owner._utcNow + dueTime;
        private TimeSpan _period = period;
        private bool _disposed;

        public DateTimeOffset? DueAt => _dueAt;

        public bool IsDue(DateTimeOffset now) => !_disposed && _dueAt is { } due && due <= now;

        /// <summary>Moves the timer to its next due time; called by the owner under its lock.</summary>
        public void Reschedule()
        {
            _dueAt = _period > TimeSpan.Zero && _dueAt is { } due
                ? due + _period
                : null;
        }

        public void Fire()
        {
            if (!_disposed)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _period = period;
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._utcNow + dueTime;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Capacity seam for pool tests that do not seed a full roster. Production reads the persisted
/// agents; these tests set the same number explicitly.
/// </summary>
internal sealed class FixedSupervisorCapacity(int capacity) : ISupervisorCapacity
{
    public int Capacity { get; set; } = Math.Max(1, capacity);

    public Task<int> GetCapacityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Math.Max(1, Capacity));

    // These pool tests assert a global width directly. No per-project roster is supplied, so the
    // worker must keep the historical even split instead of inventing a project cap of zero. The
    // scheduled set is ignored: this double has no per-project breakdown to trim.
    public Task<IReadOnlyDictionary<Guid, int>> GetProjectCapacitiesAsync(
        IReadOnlyCollection<Guid>? scheduledProjectIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());
}

/// <summary>
/// Work source double that records every call and returns a fixed item. Set
/// <see cref="Next"/> to prove the loop asked for work.
/// </summary>
internal sealed class RecordingWorkSource : IWorkSource
{
    public int Calls { get; private set; }

    public Guid? LastProjectId { get; private set; }

    public string? LastWorkerId { get; private set; }

    public WorkItem? Next { get; set; }

    public Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        LastProjectId = projectId;
        LastWorkerId = workerId;
        return Task.FromResult(Next);
    }
}

/// <summary>
/// Work source double whose answer the test controls. Each call is published on
/// <see cref="NextCallAsync"/>, so a test can prove the worker reached the source and then complete
/// or fail the call. A pending call is cancelled with the worker's token, which lets
/// <c>ExecuteAsync</c> shut down on <c>StopAsync</c>.
/// </summary>
internal sealed class GatedWorkSource : IWorkSource
{
    private readonly Channel<Call> _calls = Channel.CreateUnbounded<Call>();
    private int _callCount;

    /// <summary>Number of times the worker asked for work, including failed calls.</summary>
    public int Calls => Volatile.Read(ref _callCount);

    /// <summary>When true, the first call throws so the worker's catch-all path runs.</summary>
    public bool FailFirstCall { get; set; }

    public Task<Call> NextCallAsync() => _calls.Reader.ReadAsync().AsTask();

    public Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        var callNumber = Interlocked.Increment(ref _callCount);
        if (FailFirstCall && callNumber == 1)
        {
            // Publish the failed call so a test can tell the tick reached the source before it
            // advances the clock for the next tick.
            var failedAnswer = new TaskCompletionSource<WorkItem?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _calls.Writer.TryWrite(new Call(projectId, workerId, failedAnswer));
            throw new InvalidOperationException("The work source failed on purpose.");
        }

        var answer = new TaskCompletionSource<WorkItem?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _calls.Writer.TryWrite(new Call(projectId, workerId, answer));
        cancellationToken.Register(() => answer.TrySetCanceled(cancellationToken));
        return answer.Task;
    }

    public sealed record Call(
        Guid ProjectId,
        string WorkerId,
        TaskCompletionSource<WorkItem?> Answer);
}

/// <summary>
/// Work source whose answer is a pure function of the call number. It never blocks, so a worker
/// test can prove how many ticks happened without a clock advance. <see cref="WaitForCallsAsync"/>
/// completes when the source has been asked at least N times.
/// </summary>
internal sealed class ScriptedWorkSource(Func<int, WorkItem?> next) : IWorkSource
{
    private readonly object _gate = new();
    private readonly List<(int Count, TaskCompletionSource Completion)> _waiters = [];
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Guid? LastProjectId { get; private set; }

    public string? LastWorkerId { get; private set; }

    public Task<WorkItem?> TryGetNextAsync(
        Guid projectId,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        var call = Interlocked.Increment(ref _calls);
        LastProjectId = projectId;
        LastWorkerId = workerId;

        lock (_gate)
        {
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                if (_waiters[index].Count <= call)
                {
                    _waiters[index].Completion.TrySetResult();
                    _waiters.RemoveAt(index);
                }
            }
        }

        return Task.FromResult(next(call));
    }

    public Task WaitForCallsAsync(int count)
    {
        lock (_gate)
        {
            if (_calls >= count)
            {
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, completion));
            return completion.Task;
        }
    }
}

/// <summary>
/// Executor double: records every claim, optionally hands control to a test callback and returns a
/// scripted outcome. It never touches a repository or a run row.
/// </summary>
internal sealed class RecordingRunExecutor : IRunExecutor
{
    private readonly List<TaskClaim> _claims = [];

    public IReadOnlyList<TaskClaim> Claims
    {
        get
        {
            lock (_claims)
            {
                return _claims.ToArray();
            }
        }
    }

    public Func<TaskClaim, CancellationToken, Task<RunOutcome>>? Handler { get; set; }

    public RunOutcome Outcome { get; set; } = new()
    {
        RunId = Guid.NewGuid(),
        Status = RunStatus.Succeeded
    };

    public Task<RunOutcome> ExecuteAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        lock (_claims)
        {
            _claims.Add(claim);
        }

        return Handler is null
            ? Task.FromResult(Outcome)
            : Handler(claim, cancellationToken);
    }
}

/// <summary>
/// Lifecycle double: records the exact outcome the loop propagated and returns a scripted result.
/// Use the same trace list as the executor to prove call order.
/// </summary>
internal sealed class RecordingRunLifecycle : IRunLifecycle
{
    private readonly List<(RunOutcome Outcome, TaskClaim Claim)> _calls = [];

    public IReadOnlyList<(RunOutcome Outcome, TaskClaim Claim)> Calls
    {
        get
        {
            lock (_calls)
            {
                return _calls.ToArray();
            }
        }
    }

    public Func<RunOutcome, TaskClaim, CancellationToken, Task<RunLifecycleResult>>? Handler { get; set; }

    public RunLifecycleResult Result { get; set; } = new()
    {
        Action = RunLifecycleAction.Completed,
        FromStatus = WorkItemStatus.Review,
        ToStatus = WorkItemStatus.Done
    };

    public Task<RunLifecycleResult> ApplyAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        lock (_calls)
        {
            _calls.Add((outcome, claim));
        }

        return Handler is null
            ? Task.FromResult(Result)
            : Handler(outcome, claim, cancellationToken);
    }
}

internal static class TestClaim
{
    public static TaskClaim For(
        TaskItem task,
        string owner = "test-worker",
        int attempt = 1) => new(
        task,
        attempt,
        owner,
        DateTimeOffset.UtcNow.AddMinutes(10));
}

/// <summary>
/// Executor double that keeps each call in flight until the test releases it. It records the
/// maximum number of concurrent executions and every claim, which lets a pool test prove the
/// concurrency limit and that both ready tasks are inside the pipeline before either returns.
/// </summary>
internal sealed class GatedRunExecutor : IRunExecutor
{
    private readonly object _gate = new();
    private readonly List<TaskClaim> _claims = [];
    private readonly Queue<Waiter> _waiters = new();
    private readonly List<(int Count, TaskCompletionSource Completion)> _startWaiters = [];
    private bool _autoRelease;
    private int _active;
    private int _maxActive;
    private int _started;

    public Func<TaskClaim, RunOutcome>? OutcomeFactory { get; set; }

    public IReadOnlyList<TaskClaim> Claims
    {
        get
        {
            lock (_gate)
            {
                return _claims.ToArray();
            }
        }
    }

    public int StartedCount
    {
        get
        {
            lock (_gate)
            {
                return _started;
            }
        }
    }

    public int MaxConcurrent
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

    /// <summary>Releases the oldest blocked call, or arms the next call to complete immediately.</summary>
    public void ReleaseNext()
    {
        lock (_gate)
        {
            if (_waiters.TryDequeue(out var waiter))
            {
                waiter.Completion.TrySetResult();
            }
            else
            {
                _autoRelease = true;
            }
        }
    }

    /// <summary>
    /// Releases the oldest blocked call for one project, independent of which pipeline started
    /// first. Pool fairness tests need to release a specific project's run so a reallocation is
    /// deterministic. Returns <see langword="false"/> when that project has no blocked call.
    /// </summary>
    public bool ReleaseProject(Guid projectId)
    {
        lock (_gate)
        {
            TaskCompletionSource? target = null;
            var remaining = new Queue<Waiter>(_waiters.Count);

            while (_waiters.TryDequeue(out var waiter))
            {
                if (target is null && waiter.ProjectId == projectId)
                {
                    target = waiter.Completion;
                }
                else
                {
                    remaining.Enqueue(waiter);
                }
            }

            while (remaining.TryDequeue(out var waiter))
            {
                _waiters.Enqueue(waiter);
            }

            if (target is not null)
            {
                target.TrySetResult();
                return true;
            }

            return false;
        }
    }

    /// <summary>Releases every blocked call and lets later calls complete immediately.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            _autoRelease = true;
            while (_waiters.TryDequeue(out var waiter))
            {
                waiter.Completion.TrySetResult();
            }
        }
    }

    /// <summary>Makes later calls block again; used when a test observes a second pool pass.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _autoRelease = false;
        }
    }

    /// <summary>Resets the observed maximum to the current active count.</summary>
    public void ResetConcurrencyObservation()
    {
        lock (_gate)
        {
            _maxActive = _active;
        }
    }

    public async Task<RunOutcome> ExecuteAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? waiter = null;

        lock (_gate)
        {
            _claims.Add(claim);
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
                _waiters.Enqueue(new Waiter(claim.ProjectId, waiter));
            }
        }

        if (waiter is not null)
        {
            await waiter.Task.WaitAsync(cancellationToken);
        }
        else
        {
            await Task.Yield();
        }

        lock (_gate)
        {
            _active--;
        }

        var outcome = OutcomeFactory?.Invoke(claim) ?? new RunOutcome
        {
            RunId = Guid.NewGuid(),
            Status = RunStatus.Succeeded,
            WorktreePath = $"/worktrees/{claim.TaskId:N}",
            BranchName = $"atrium/{claim.TaskId:N}"
        };
        return outcome;
    }

    private sealed record Waiter(Guid ProjectId, TaskCompletionSource Completion);
}

/// <summary>
/// Reviewer double for concurrency tests. Every call is recorded with the exact outcome and
/// claim, and the returned approval id is derived from the run id so two concurrent reviews can
/// be proven independent instead of sharing one fabricated result.
/// </summary>
internal sealed class RecordingReviewGate : IReviewGate
{
    private readonly object _gate = new();
    private readonly List<(RunOutcome Outcome, Guid TaskId, Guid? RunId)> _calls = [];

    public IReadOnlyList<(RunOutcome Outcome, Guid TaskId, Guid? RunId)> Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default) =>
        RecordAsync(outcome, claim.TaskId);

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default) =>
        RecordAsync(outcome, taskId);

    private Task<ReviewGateResult> RecordAsync(RunOutcome outcome, Guid taskId)
    {
        lock (_gate)
        {
            _calls.Add((outcome, taskId, outcome.RunId));
        }

        return Task.FromResult(new ReviewGateResult(
            ReviewGateOutcome.Approved,
            outcome.RunId,
            null,
            null,
            null,
            $"reviewed {taskId:N}"));
    }
}

/// <summary>
/// Review gate double that holds the reviewer session open until the test releases it. It proves
/// the loop reserves one reviewer lane while a builder pipeline continues, and that a second tick
/// does not start a duplicate session.
/// </summary>
internal sealed class BlockingReviewGate : IReviewGate
{
    private readonly TaskCompletionSource<bool> _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly List<Guid> _startedTaskIds = [];
    private readonly List<(Guid? RunId, Guid TaskId, ReviewGateResult Result)> _reviews = [];
    private int _calls;

    public Task Started => _started.Task;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>
    /// The exact task each reviewer call started (blocked or completed), in start order. Rotation
    /// tests use it to prove which project's review took the single lane before it is released.
    /// </summary>
    public IReadOnlyList<Guid> StartedTaskIds
    {
        get
        {
            lock (_gate)
            {
                return _startedTaskIds.ToArray();
            }
        }
    }

    /// <summary>
    /// One entry per completed reviewer call, in completion order. It records the exact run and the
    /// returned approval so a pool test can prove each completed builder run was reviewed once
    /// instead of only counting the calls that were still blocked.
    /// </summary>
    public IReadOnlyList<(Guid? RunId, Guid TaskId, ReviewGateResult Result)> Reviews
    {
        get
        {
            lock (_gate)
            {
                return _reviews.ToArray();
            }
        }
    }

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default) =>
        ReviewAsync(outcome, claim.TaskId, cancellationToken);

    public async Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        lock (_gate)
        {
            _startedTaskIds.Add(taskId);
        }

        _started.TrySetResult(true);
        await _release.Task.WaitAsync(cancellationToken);

        var result = new ReviewGateResult(
            ReviewGateOutcome.Approved,
            outcome.RunId,
            null,
            null,
            null,
            $"reviewed {taskId:N}");
        lock (_gate)
        {
            _reviews.Add((outcome.RunId, taskId, result));
        }

        return result;
    }

    public void Complete() => _release.TrySetResult(true);
}

/// <summary>
/// Queue decorator that counts recovery attempts and can fail a scripted number of them before
/// delegating. Every other operation goes straight to the real queue, so a worker test keeps the
/// real PostgreSQL claim and recovery transactions.
/// </summary>
internal sealed class CountingTaskQueue(ITaskQueue inner) : ITaskQueue
{
    private readonly object _gate = new();
    private int _recoveryCalls;
    private int _unstaffedCalls;
    private int _claimableProbeCalls;
    private int _failuresRemaining;

    /// <summary>Number of <see cref="RecoverExpiredAsync"/> attempts, including failed ones.</summary>
    public int RecoveryCalls => Volatile.Read(ref _recoveryCalls);

    /// <summary>Number of <see cref="GetUnstaffedReadyAsync"/> reads, including diagnostic reads.</summary>
    public int UnstaffedCalls => Volatile.Read(ref _unstaffedCalls);

    /// <summary>Number of the pool's bounded new-work probes (the exact claim predicate).</summary>
    public int ClaimableProbeCalls => Volatile.Read(ref _claimableProbeCalls);

    /// <summary>When positive, that many recovery attempts throw before reaching the real queue.</summary>
    public int FailuresRemaining
    {
        get
        {
            lock (_gate)
            {
                return _failuresRemaining;
            }
        }

        set
        {
            lock (_gate)
            {
                _failuresRemaining = value;
            }
        }
    }

    public Task<TaskClaim?> TryClaimAsync(
        Guid projectId,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken = default) =>
        inner.TryClaimAsync(projectId, owner, lease, cancellationToken);

    public Task<bool> RenewAsync(
        TaskClaim claim,
        DateTimeOffset until,
        CancellationToken cancellationToken = default) =>
        inner.RenewAsync(claim, until, cancellationToken);

    public Task<bool> ReleaseAsync(
        TaskClaim claim,
        CancellationToken cancellationToken = default) =>
        inner.ReleaseAsync(claim, cancellationToken);

    public Task<bool> RequeueAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default) =>
        inner.RequeueAsync(claim, availableAt, cancellationToken);

    public Task<bool> RequeueInfrastructureAsync(
        TaskClaim claim,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken = default) =>
        inner.RequeueInfrastructureAsync(claim, availableAt, cancellationToken);

    public Task<bool> BlockAsync(
        TaskClaim claim,
        TaskStopReason reason,
        string detail,
        CancellationToken cancellationToken = default) =>
        inner.BlockAsync(claim, reason, detail, cancellationToken);

    public Task<int> EnforceAttemptBudgetAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        inner.EnforceAttemptBudgetAsync(projectId, now, cancellationToken);

    public Task<int> CountReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.CountReadyAsync(projectId, cancellationToken);

    public Task<bool> HasClaimableWorkAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _claimableProbeCalls);
        return inner.HasClaimableWorkAsync(projectId, cancellationToken);
    }

    public Task<DateTimeOffset?> GetNextReadyAtAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.GetNextReadyAtAsync(projectId, cancellationToken);

    public Task<int> CountDeferredReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.CountDeferredReadyAsync(projectId, cancellationToken);

    public Task<UnstaffedReadyWork?> GetUnstaffedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _unstaffedCalls);
        return inner.GetUnstaffedReadyAsync(projectId, cancellationToken);
    }

    public Task<WorkerCapacityReadyWork?> GetWorkerCapacityBlockedReadyAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.GetWorkerCapacityBlockedReadyAsync(projectId, cancellationToken);

    public Task<IReadOnlyList<RoleReadyWork>> GetClaimableReadyByRoleAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.GetClaimableReadyByRoleAsync(projectId, cancellationToken);

    public Task<IReadOnlyList<Guid>> GetClaimableReadyTaskIdsAsync(
        Guid projectId,
        CancellationToken cancellationToken = default) =>
        inner.GetClaimableReadyTaskIdsAsync(projectId, cancellationToken);

    public Task<int> RecoverExpiredAsync(
        Guid projectId,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _recoveryCalls);

        lock (_gate)
        {
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                throw new InvalidOperationException("The lease recovery failed on purpose.");
            }
        }

        return inner.RecoverExpiredAsync(projectId, now, cancellationToken);
    }
}

/// <summary>
/// A reviewer gate that records the call and never starts a session. Loop tests that use the
/// temporary auto-complete policy or a recording lifecycle do not exercise the reviewer; the
/// dedicated review-gate tests use the real <see cref="ReviewGate"/>.
/// </summary>
internal sealed class NoOpReviewGate : IReviewGate
{
    public int Calls { get; private set; }

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        TaskClaim claim,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(ReviewGateResult.Skipped);
    }

    public Task<ReviewGateResult> ReviewAsync(
        RunOutcome outcome,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(ReviewGateResult.Skipped);
    }
}

/// <summary>
/// A persisted language source with one fixed code. Supervisor tests use it to prove a prompt
/// reads the durable setting instead of the ambient culture of the test process.
/// </summary>
internal sealed class FixedLanguageSettingSource(string language) : ILanguageSettingSource
{
    public Task<string> GetLanguageAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(language);
}
