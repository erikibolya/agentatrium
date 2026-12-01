using System.Threading.Channels;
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
    private readonly TaskCompletionSource _timerCreated =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset _utcNow;

    public ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    /// <summary>
    /// Completes when a timer is created. <c>BackgroundService.StartAsync</c> runs
    /// <c>ExecuteAsync</c> through <c>Task.Run</c>, so a test must wait for the worker's timer before
    /// advancing the clock; otherwise the timer would be armed after the advance.
    /// </summary>
    public Task WaitForTimerAsync() => _timerCreated.Task;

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
            _timerCreated.TrySetResult();
            return timer;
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
