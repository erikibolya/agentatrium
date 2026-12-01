namespace AgentAtrium.Supervisor;

/// <summary>
/// In-memory view of the supervisor for the dashboard. This is process state only; the durable
/// project-loop row is the source of truth for stops and pauses.
/// </summary>
public sealed class SupervisorState(TimeProvider time)
{
    private readonly object _gate = new();
    private bool _isAlive;
    private string _workerId = string.Empty;
    private string _status = "idle";
    private DateTimeOffset? _lastTick;
    private Guid? _activeTaskId;
    private DateTimeOffset? _lastRecoveryAt;
    private int? _lastRecoveredCount;
    private string? _lastRecoveryError;
    private string? _statusBeforeRecovery;

    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new SupervisorSnapshot(
                _isAlive,
                _workerId,
                _status,
                _lastTick,
                _activeTaskId,
                _lastRecoveryAt,
                _lastRecoveredCount,
                _lastRecoveryError);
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
            _activeTaskId = null;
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

    public void SetStatus(string status, Guid? activeTaskId = null)
    {
        lock (_gate)
        {
            _status = status;
            _activeTaskId = activeTaskId;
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
    string? LastRecoveryError = null);
