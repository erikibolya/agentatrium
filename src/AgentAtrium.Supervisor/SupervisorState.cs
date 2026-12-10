using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>
/// In-memory view of the supervisor for the dashboard. This is process state only; the durable
/// project-loop row is the source of truth for stops and pauses.
/// </summary>
/// <remarks>
/// A bounded supervisor can execute several pipelines at once, so the state keeps every active task
/// id, not just the newest one. <see cref="SupervisorSnapshot.ActiveTaskId"/> remains the first
/// active id for callers that still expect one task. The roster-derived capacity is mirrored here
/// so the board can render <c>active / capacity</c> without inventing a limit.
/// </remarks>
public sealed class SupervisorState(TimeProvider time)
{
    private readonly object _gate = new();
    private bool _isAlive;
    private string _workerId = string.Empty;
    private string _status = "idle";
    private DateTimeOffset? _lastTick;
    private readonly List<Guid> _activeTaskIds = [];
    private DateTimeOffset? _lastRecoveryAt;
    private int? _lastRecoveredCount;
    private string? _lastRecoveryError;
    private string? _statusBeforeRecovery;
    private int _capacity = 1;
    private IReadOnlyList<SupervisorProjectShare> _projectLoads = [];
    private SupervisorLeaseSnapshot? _lease;

    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            var activeTaskIds = _activeTaskIds.ToArray();
            return new SupervisorSnapshot(
                _isAlive,
                _workerId,
                _status,
                _lastTick,
                activeTaskIds.Length > 0 ? activeTaskIds[0] : null,
                _lastRecoveryAt,
                _lastRecoveredCount,
                _lastRecoveryError,
                activeTaskIds,
                _capacity,
                _projectLoads.ToArray(),
                _lease);
        }
    }

    /// <summary>Marks the worker alive and records which worker is ticking.</summary>
    public void MarkAlive(string workerId)
    {
        lock (_gate)
        {
            _isAlive = true;
            _workerId = workerId;
        }
    }

    /// <summary>Marks the worker gone after shutdown.</summary>
    public void MarkStopped()
    {
        lock (_gate)
        {
            _isAlive = false;
            _status = "stopped";
            _activeTaskIds.Clear();
            _statusBeforeRecovery = null;
        }
    }

    /// <summary>Records the start time of a tick.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            _lastTick = time.GetUtcNow();
        }
    }

    /// <summary>
    /// Projects a status. Passing an active task id replaces the active set with that one id;
    /// omitting it clears the set. Pipeline code must use <see cref="AddActiveTask"/> and
    /// <see cref="RemoveActiveTask"/> so concurrent pipelines do not erase each other.
    /// </summary>
    public void SetStatus(string status, Guid? activeTaskId = null)
    {
        lock (_gate)
        {
            _status = status;
            _activeTaskIds.Clear();
            if (activeTaskId is { } id)
            {
                _activeTaskIds.Add(id);
            }
        }
    }

    /// <summary>Adds one in-flight task and reports the worker as running.</summary>
    public void AddActiveTask(Guid taskId)
    {
        lock (_gate)
        {
            if (!_activeTaskIds.Contains(taskId))
            {
                _activeTaskIds.Add(taskId);
            }

            _status = "running";
        }
    }

    /// <summary>
    /// Removes one finished task. The status returns to idle only when no other pipeline remains;
    /// a concurrent pipeline must keep the worker shown as running.
    /// </summary>
    public void RemoveActiveTask(Guid taskId)
    {
        lock (_gate)
        {
            _activeTaskIds.Remove(taskId);
            if (_activeTaskIds.Count == 0
                && string.Equals(_status, "running", StringComparison.Ordinal))
            {
                _status = "idle";
            }
        }
    }

    /// <summary>Records the roster-derived capacity for the board.</summary>
    public void SetCapacity(int capacity)
    {
        lock (_gate)
        {
            _capacity = Math.Max(1, capacity);
        }
    }

    /// <summary>
    /// Records the durable supervisor-lease projection. The worker and API read the same snapshot,
    /// so a passive instance is visible as passive instead of looking like an idle scheduler.
    /// </summary>
    public void SetLease(SupervisorLeaseSnapshot lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_gate)
        {
            _lease = lease;
        }
    }

    /// <summary>
    /// Records the per-project builder-slot plan from the last scheduling decision. A human sees
    /// which project holds which share, and a project with fewer active pipelines than its share is
    /// waiting for the next free slot.
    /// </summary>
    public void SetProjectLoads(IReadOnlyList<SupervisorProjectShare> loads)
    {
        lock (_gate)
        {
            _projectLoads = loads.ToArray();
        }
    }

    /// <summary>
    /// Reports that a lease-recovery attempt is in progress. The previous status is restored when
    /// the attempt completes, fails or is cancelled, so recovery never leaves the worker looking
    /// busy after it returned.
    /// </summary>
    public void BeginRecovery()
    {
        lock (_gate)
        {
            if (!string.Equals(_status, "recovering", StringComparison.Ordinal))
            {
                _statusBeforeRecovery = _status;
                _status = "recovering";
            }
        }
    }

    /// <summary>Records a successful recovery attempt and restores the previous status.</summary>
    public void CompleteRecovery(DateTimeOffset at, int recovered)
    {
        lock (_gate)
        {
            _lastRecoveryAt = at;
            _lastRecoveredCount = recovered;
            _lastRecoveryError = null;
            RestoreStatusAfterRecovery();
        }
    }

    /// <summary>
    /// Records a failed recovery attempt. The previous successful count is kept; the error is the
    /// honest evidence that the latest attempt did not reclaim anything.
    /// </summary>
    public void FailRecovery(DateTimeOffset at, string error)
    {
        lock (_gate)
        {
            _lastRecoveryAt = at;
            _lastRecoveryError = error;
            RestoreStatusAfterRecovery();
        }
    }

    /// <summary>Restores the previous status after a cancelled attempt without recording an error.</summary>
    public void CancelRecovery()
    {
        lock (_gate)
        {
            RestoreStatusAfterRecovery();
        }
    }

    private void RestoreStatusAfterRecovery()
    {
        if (string.Equals(_status, "recovering", StringComparison.Ordinal))
        {
            _status = _statusBeforeRecovery ?? "idle";
        }

        _statusBeforeRecovery = null;
    }
}

public sealed record SupervisorSnapshot(
    bool IsAlive,
    string WorkerId,
    string Status,
    DateTimeOffset? LastTick,
    Guid? ActiveTaskId,
    DateTimeOffset? LastRecoveryAt = null,
    int? LastRecoveredCount = null,
    string? LastRecoveryError = null,
    IReadOnlyList<Guid>? ActiveTaskIds = null,
    int Capacity = 1,
    IReadOnlyList<SupervisorProjectShare>? ProjectLoads = null,
    SupervisorLeaseSnapshot? Lease = null)
{
    /// <summary>
    /// Every in-flight task. A snapshot built by older test code with only
    /// <see cref="ActiveTaskId"/> still reports one active task instead of none.
    /// </summary>
    public IReadOnlyList<Guid> ActiveTasks => ActiveTaskIds
        ?? (ActiveTaskId is { } id ? [id] : Array.Empty<Guid>());

    /// <summary>The number of pipelines currently in flight.</summary>
    public int ActiveCount => ActiveTasks.Count;

    /// <summary>
    /// The builder-share plan from the last scheduling decision. Empty for a snapshot built
    /// without pool evidence; an eligible project here with <c>Active &lt; Slots</c> (including a
    /// zero-slot project behind the capacity) is waiting for a slot, an eligible project with
    /// <c>Active &gt; Slots</c> is over share and starts nothing new, and an ineligible project
    /// with an <c>Active</c> run shows a slot that is still draining.
    /// </summary>
    public IReadOnlyList<SupervisorProjectShare> Loads => ProjectLoads ?? [];

    /// <summary>
    /// Projects that want a builder pipeline they do not hold yet, including a ready project that
    /// received zero slots because there are more ready projects than free slots.
    /// </summary>
    public IReadOnlyList<Guid> WaitingProjects => Loads
        .Where(load => load.Waiting)
        .Select(load => load.ProjectId)
        .ToArray();
}
