using AgentAtrium.Core.Domain;
using Microsoft.Extensions.Logging;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Coordinates the bounded pool of supervisor pipelines. It serialises only the claim decision:
/// the stop gates, the single <see cref="IWorkSource"/> call and the in-flight registration happen
/// under one gate, while the executor, lifecycle and reviewer run concurrently outside it.
/// </summary>
/// <remarks>
/// <para>
/// The gate is what makes a QueueEmpty stop safe with concurrency. A claim is registered in the
/// active set before the gate is released, so no other tick can observe an empty queue and write a
/// QueueEmpty stop while that pipeline is in flight. When the work source returns nothing, the
/// same gate guarantees the active count cannot change underneath the decision.
/// </para>
/// <para>
/// The limit is read from the durable settings row by the worker on each wake and written here via
/// <see cref="SetLimit"/>. It is deliberately independent of the process-lifetime options value:
/// changing it in the UI takes effect on the next worker wake without restarting the host.
/// </para>
/// </remarks>
public sealed class SupervisorRunCoordinator(
    SupervisorState state,
    ILogger<SupervisorRunCoordinator>? logger = null)
{
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly object _activeGate = new();
    private readonly HashSet<Guid> _active = [];
    private int _limit = SupervisorConcurrencyLimits.Default;
    private int _reviewInFlight;

    public int MaxConcurrentRuns => Volatile.Read(ref _limit);

    public int ActiveCount
    {
        get
        {
            lock (_activeGate)
            {
                return _active.Count;
            }
        }
    }

    public bool HasInFlight => ActiveCount > 0;

    /// <summary>
    /// Whether one reviewer session is already advancing a review. Reviewers get their own slot:
    /// they must not be counted as builder pipelines, and a second reviewer must not start while
    /// the first still holds the worker's reviewer lane.
    /// </summary>
    public bool ReviewInFlight
    {
        get
        {
            lock (_activeGate)
            {
                return _reviewInFlight > 0;
            }
        }
    }

    /// <summary>
    /// Reserves the single reviewer slot. The caller must release it with <see cref="EndReview"/>
    /// in a finally block. A review backlog may not start a second session in parallel.
    /// </summary>
    public bool TryBeginReview()
    {
        lock (_activeGate)
        {
            if (_reviewInFlight > 0)
            {
                return false;
            }

            _reviewInFlight = 1;
            return true;
        }
    }

    /// <summary>Releases the reviewer slot after the session finishes, fails or is cancelled.</summary>
    public void EndReview()
    {
        lock (_activeGate)
        {
            _reviewInFlight = 0;
        }
    }

    public IReadOnlyList<Guid> ActiveTaskIds
    {
        get
        {
            lock (_activeGate)
            {
                return _active.ToArray();
            }
        }
    }

    /// <summary>
    /// Sets the effective limit. A value outside the documented range is clamped rather than
    /// throwing: the store and options validation reject it first, but a direct test or a repaired
    /// database row must never make the worker unusable.
    /// </summary>
    public void SetLimit(int limit)
    {
        var normalized = SupervisorConcurrencyLimits.Normalize(limit);
        if (limit != normalized)
        {
            logger?.LogWarning(
                "Supervisor concurrency limit {Limit} is outside {Min}..{Max}; using {Normalized}.",
                limit,
                SupervisorConcurrencyLimits.Min,
                SupervisorConcurrencyLimits.Max,
                normalized);
        }

        Volatile.Write(ref _limit, normalized);
        state.SetConcurrencyLimit(normalized);
    }

    /// <summary>Waits for the claim gate. Every caller must release it in a finally block.</summary>
    public Task EnterClaimGateAsync(CancellationToken cancellationToken = default) =>
        _claimGate.WaitAsync(cancellationToken);

    public void ExitClaimGate() => _claimGate.Release();

    /// <summary>
    /// Adds a claimed task to the in-flight set. The caller holds the claim gate, so the count and
    /// the stop decision cannot race a registration.
    /// </summary>
    public void Register(Guid taskId)
    {
        lock (_activeGate)
        {
            _active.Add(taskId);
        }

        state.AddActiveTask(taskId);
    }

    /// <summary>Removes a finished pipeline from the in-flight set.</summary>
    public void Complete(Guid taskId)
    {
        lock (_activeGate)
        {
            _active.Remove(taskId);
        }

        state.RemoveActiveTask(taskId);
    }
}
