namespace AgentAtrium.Supervisor;

public sealed class SupervisorState
{
    private readonly object _gate = new();
    private bool _isRunning;
    private string _status = "idle";
    private string? _currentTask;
    private DateTimeOffset? _lastTick;

    public SupervisorSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new SupervisorSnapshot(_isRunning, _status, _currentTask, _lastTick);
        }
    }

    public void SetStatus(string status, string? currentTask = null)
    {
        lock (_gate)
        {
            _status = status;
            _currentTask = currentTask;
        }
    }

    public void SetRunning(bool isRunning, string status, string? currentTask = null)
    {
        lock (_gate)
        {
            _isRunning = isRunning;
            _status = status;
            _currentTask = currentTask;
        }
    }

    public void Tick()
    {
        lock (_gate)
        {
            _lastTick = DateTimeOffset.UtcNow;
        }
    }
}

public sealed record SupervisorSnapshot(
    bool IsRunning,
    string Status,
    string? CurrentTask,
    DateTimeOffset? LastTick);
