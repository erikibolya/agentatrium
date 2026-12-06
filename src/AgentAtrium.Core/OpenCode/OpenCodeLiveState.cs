namespace AgentAtrium.Core.OpenCode;

/// <summary>One tool call in the bounded live timeline of a session.</summary>
public sealed record OpenCodeLiveTool(
    string Name,
    string Status,
    string? CallId,
    DateTimeOffset At);

/// <summary>
/// The live, in-memory projection of one OpenCode session. It is the only thing the board and the
/// office render for "OpenCode activity"; the office must never invent additional state.
/// </summary>
public sealed record OpenCodeLiveSession(
    string SessionId,
    string Title,
    string? Directory,
    string Status,
    string? CurrentTool,
    string? CurrentToolStatus,
    bool WaitingForApproval,
    bool IsReasoning,
    DateTimeOffset LastEventAt,
    bool Connected,
    decimal CostUsd,
    long InputTokens,
    long OutputTokens,
    IReadOnlyList<OpenCodeLiveTool> Tools,
    int EventCount);

/// <summary>The whole bounded live projection plus the stream connection state.</summary>
public sealed record OpenCodeLiveSnapshot(
    IReadOnlyList<OpenCodeLiveSession> Sessions,
    bool IsConnected,
    DateTimeOffset? LastEventAt,
    DateTimeOffset UpdatedAt)
{
    public static OpenCodeLiveSnapshot Empty(DateTimeOffset at) => new([], false, null, at);
}

/// <summary>
/// Thread-safe live projection of the OpenCode event stream, keyed by session id. The projection
/// lives only in memory (no schema, no run rows) and is bounded so a misbehaving server cannot
/// grow it without limit. Replaying the same event is idempotent.
/// </summary>
public interface IOpenCodeLiveState
{
    /// <summary>Applies one normalized event. Unknown signals are ignored.</summary>
    void Apply(OpenCodeLiveEvent liveEvent, DateTimeOffset at);

    /// <summary>
    /// Reconciles the projection with the authoritative active-session list: sessions that
    /// vanished are removed, new ones are added and existing live detail is kept.
    /// </summary>
    void Reconcile(IReadOnlyList<OpenCodeSessionInfo> activeSessions, DateTimeOffset at);

    /// <summary>Records whether the SSE connection is currently delivering events.</summary>
    void SetConnection(bool connected, DateTimeOffset at);

    void Remove(string sessionId);

    OpenCodeLiveSnapshot Snapshot();
}

/// <summary>
/// Lock-protected <see cref="IOpenCodeLiveState"/>. Session count and per-session tool history are
/// bounded; the oldest session is evicted first when the cap is reached.
/// </summary>
public sealed class OpenCodeLiveState : IOpenCodeLiveState
{
    public const int DefaultMaxSessions = 128;
    public const int DefaultMaxToolsPerSession = 12;
    private const int MaxAppliedKeysPerSession = 512;

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly int _maxSessions;
    private readonly int _maxTools;
    private bool _connected;
    private DateTimeOffset? _lastEventAt;
    private DateTimeOffset _updatedAt = DateTimeOffset.MinValue;

    public OpenCodeLiveState(
        int maxSessions = DefaultMaxSessions,
        int maxToolsPerSession = DefaultMaxToolsPerSession)
    {
        _maxSessions = Math.Max(1, maxSessions);
        _maxTools = Math.Max(1, maxToolsPerSession);
    }

    public void Apply(OpenCodeLiveEvent liveEvent, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(liveEvent);

        if (!liveEvent.IsKnown)
        {
            return;
        }

        lock (_gate)
        {
            _updatedAt = at;
            _lastEventAt = _lastEventAt is { } last && last > at ? last : at;

            if (liveEvent.Signal == OpenCodeLiveSignal.SessionDeleted)
            {
                if (!string.IsNullOrWhiteSpace(liveEvent.SessionId))
                {
                    _sessions.Remove(liveEvent.SessionId);
                }

                return;
            }

            if (string.IsNullOrWhiteSpace(liveEvent.SessionId))
            {
                // An event with no session cannot be attributed; ignore it instead of guessing.
                return;
            }

            var session = GetOrCreate(liveEvent.SessionId, at);
            session.LastEventAt = at;
            session.EventCount++;

            switch (liveEvent.Signal)
            {
                case OpenCodeLiveSignal.SessionCreated:
                case OpenCodeLiveSignal.SessionUpdated:
                    ApplyIdentity(session, liveEvent);
                    if (string.Equals(liveEvent.Status, "idle", StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyIdle(session);
                    }

                    break;

                case OpenCodeLiveSignal.SessionStatus:
                    if (!string.IsNullOrWhiteSpace(liveEvent.Status))
                    {
                        session.Status = liveEvent.Status;
                    }

                    if (string.Equals(liveEvent.Status, "idle", StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyIdle(session);
                    }

                    break;

                case OpenCodeLiveSignal.MessageText:
                    session.Status = ActiveStatus;
                    session.IsReasoning = false;
                    break;

                case OpenCodeLiveSignal.Reasoning:
                    session.Status = ActiveStatus;
                    session.IsReasoning = true;
                    break;

                case OpenCodeLiveSignal.ToolStarted:
                case OpenCodeLiveSignal.ToolCompleted:
                case OpenCodeLiveSignal.ToolFailed:
                    if (IsDuplicateToolEvent(session, liveEvent))
                    {
                        break;
                    }

                    ApplyTool(session, liveEvent, at);
                    break;

                case OpenCodeLiveSignal.PermissionRequested:
                    session.WaitingForApproval = true;
                    session.Status = WaitingStatus;
                    if (!string.IsNullOrWhiteSpace(liveEvent.ToolName))
                    {
                        session.CurrentTool = liveEvent.ToolName;
                    }

                    session.CurrentToolStatus = WaitingStatus;
                    break;

                case OpenCodeLiveSignal.PermissionResolved:
                    session.WaitingForApproval = false;
                    if (string.Equals(session.CurrentToolStatus, WaitingStatus, StringComparison.Ordinal))
                    {
                        session.CurrentTool = null;
                        session.CurrentToolStatus = null;
                    }

                    session.Status = ActiveStatus;
                    break;

                case OpenCodeLiveSignal.Idle:
                    ApplyIdle(session);
                    break;

                case OpenCodeLiveSignal.Usage:
                    ApplyUsage(session, liveEvent);
                    break;
            }

            EnforceSessionBound();
        }
    }

    public void Reconcile(IReadOnlyList<OpenCodeSessionInfo> activeSessions, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(activeSessions);

        lock (_gate)
        {
            _updatedAt = at;

            var active = new Dictionary<string, OpenCodeSessionInfo>(StringComparer.Ordinal);
            foreach (var info in activeSessions)
            {
                if (info is not null && !string.IsNullOrWhiteSpace(info.Id))
                {
                    active[info.Id] = info;
                }
            }

            // The active-session API is authoritative: a session that is no longer active is
            // gone. It is removed, not left behind as a ghost.
            foreach (var stale in _sessions.Keys.Where(id => !active.ContainsKey(id)).ToArray())
            {
                _sessions.Remove(stale);
            }

            foreach (var (id, info) in active)
            {
                var session = GetOrCreate(id, at);
                if (!string.IsNullOrWhiteSpace(info.Title))
                {
                    session.Title = info.Title;
                }

                if (!string.IsNullOrWhiteSpace(info.Directory))
                {
                    session.Directory = info.Directory;
                }

                if (!string.IsNullOrWhiteSpace(info.Status))
                {
                    session.Status = info.Status;
                    // An idle event missed while the stream was down is healed here: the
                    // authoritative API says the session is idle, so its tool cannot still be
                    // the current one.
                    if (string.Equals(info.Status, "idle", StringComparison.OrdinalIgnoreCase))
                    {
                        ApplyIdle(session);
                    }
                }
            }

            EnforceSessionBound();
        }
    }

    public void SetConnection(bool connected, DateTimeOffset at)
    {
        lock (_gate)
        {
            _connected = connected;
            _updatedAt = at;
        }
    }

    public void Remove(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_gate)
        {
            _sessions.Remove(sessionId);
        }
    }

    public OpenCodeLiveSnapshot Snapshot()
    {
        lock (_gate)
        {
            var sessions = _sessions.Values
                .OrderByDescending(session => session.LastEventAt)
                .ThenBy(session => session.SessionId, StringComparer.Ordinal)
                .Select(session => session.ToRecord(_connected))
                .ToArray();

            return new OpenCodeLiveSnapshot(sessions, _connected, _lastEventAt, _updatedAt);
        }
    }

    private const string ActiveStatus = "running";
    private const string WaitingStatus = "waiting";

    private SessionEntry GetOrCreate(string sessionId, DateTimeOffset at)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            session = new SessionEntry(sessionId, at);
            _sessions[sessionId] = session;
        }

        return session;
    }

    private static void ApplyIdentity(SessionEntry session, OpenCodeLiveEvent liveEvent)
    {
        if (!string.IsNullOrWhiteSpace(liveEvent.Title))
        {
            session.Title = liveEvent.Title;
        }

        if (!string.IsNullOrWhiteSpace(liveEvent.Directory))
        {
            session.Directory = liveEvent.Directory;
        }

        if (!string.IsNullOrWhiteSpace(liveEvent.Status))
        {
            session.Status = liveEvent.Status;
        }
    }

    private static void ApplyIdle(SessionEntry session)
    {
        session.Status = "idle";
        session.CurrentTool = null;
        session.CurrentToolStatus = null;
        session.IsReasoning = false;
        session.WaitingForApproval = false;
    }

    private void ApplyTool(SessionEntry session, OpenCodeLiveEvent liveEvent, DateTimeOffset at)
    {
        var name = string.IsNullOrWhiteSpace(liveEvent.ToolName) ? "tool" : liveEvent.ToolName;
        var status = string.IsNullOrWhiteSpace(liveEvent.ToolStatus)
            ? liveEvent.Signal switch
            {
                OpenCodeLiveSignal.ToolCompleted => "completed",
                OpenCodeLiveSignal.ToolFailed => "error",
                _ => "running"
            }
            : liveEvent.ToolStatus;

        session.CurrentTool = name;
        session.CurrentToolStatus = status;
        session.Status = ActiveStatus;
        session.IsReasoning = false;
        session.WaitingForApproval = false;

        var key = liveEvent.CallId
            ?? liveEvent.PartId
            ?? $"{liveEvent.MessageId}:{name}";

        var existing = session.Tools.FirstOrDefault(tool => tool.Key == key);
        if (existing is null)
        {
            session.Tools.Add(new ToolEntry(key, name, status, at));
        }
        else
        {
            existing.Name = name;
            existing.Status = status;
            existing.At = at;
        }

        while (session.Tools.Count > _maxTools)
        {
            session.Tools.RemoveAt(0);
        }
    }

    /// <summary>
    /// A replayed tool part carries the same message/part/call id and status. The first copy is
    /// applied; the replay updates the timestamp only, never duplicates a timeline row.
    /// </summary>
    private static bool IsDuplicateToolEvent(SessionEntry session, OpenCodeLiveEvent liveEvent)
    {
        var status = liveEvent.ToolStatus ?? liveEvent.Signal.ToString();
        var key = $"tool:{liveEvent.MessageId}:{liveEvent.PartId}:{liveEvent.CallId}:{status}";
        if (!session.AppliedKeys.Add(key))
        {
            return true;
        }

        while (session.AppliedKeys.Count > MaxAppliedKeysPerSession)
        {
            session.AppliedKeys.Remove(session.AppliedKeys.First());
        }

        return false;
    }

    private static void ApplyUsage(SessionEntry session, OpenCodeLiveEvent liveEvent)
    {
        // OpenCode reports cumulative usage. Assignment (with a monotonic guard) is idempotent:
        // replaying the same event cannot add its cost or tokens a second time.
        if (liveEvent.CostUsd is { } cost && cost > session.CostUsd)
        {
            session.CostUsd = cost;
        }

        if (liveEvent.InputTokens is { } input && input > session.InputTokens)
        {
            session.InputTokens = input;
        }

        if (liveEvent.OutputTokens is { } output && output > session.OutputTokens)
        {
            session.OutputTokens = output;
        }
    }

    private void EnforceSessionBound()
    {
        if (_sessions.Count <= _maxSessions)
        {
            return;
        }

        foreach (var stale in _sessions.Values
                     .OrderBy(session => session.LastEventAt)
                     .ThenBy(session => session.SessionId, StringComparer.Ordinal)
                     .Take(_sessions.Count - _maxSessions)
                     .Select(session => session.SessionId)
                     .ToArray())
        {
            _sessions.Remove(stale);
        }
    }

    private sealed class SessionEntry(string sessionId, DateTimeOffset at)
    {
        public string SessionId { get; } = sessionId;
        public string Title { get; set; } = DefaultTitle;
        public string? Directory { get; set; }
        public string Status { get; set; } = "running";
        public string? CurrentTool { get; set; }
        public string? CurrentToolStatus { get; set; }
        public bool WaitingForApproval { get; set; }
        public bool IsReasoning { get; set; }
        public DateTimeOffset LastEventAt { get; set; } = at;
        public decimal CostUsd { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public int EventCount { get; set; }
        public List<ToolEntry> Tools { get; } = [];
        public HashSet<string> AppliedKeys { get; } = new(StringComparer.Ordinal);

        public OpenCodeLiveSession ToRecord(bool connected) => new(
            SessionId,
            Title,
            Directory,
            Status,
            CurrentTool,
            CurrentToolStatus,
            WaitingForApproval,
            IsReasoning,
            LastEventAt,
            connected,
            CostUsd,
            InputTokens,
            OutputTokens,
            Tools.Select(tool => new OpenCodeLiveTool(tool.Name, tool.Status, tool.Key, tool.At)).ToArray(),
            EventCount);
    }

    private sealed class ToolEntry(string key, string name, string status, DateTimeOffset at)
    {
        public string Key { get; } = key;
        public string Name { get; set; } = name;
        public string Status { get; set; } = status;
        public DateTimeOffset At { get; set; } = at;
    }

    private const string DefaultTitle = "OpenCode session";
}
