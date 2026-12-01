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

    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new SupervisorSnapshot(_isAlive, _workerId, _status, _lastTick, _activeTaskId);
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
        }
    }

    /// <summary>Records the time of a completed tick.</summary>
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
}

public sealed record SupervisorSnapshot(
    bool IsAlive,
    string WorkerId,
    string Status,
    DateTimeOffset? LastTick,
    Guid? ActiveTaskId);
