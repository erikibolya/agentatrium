using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Queue;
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
/// same gate guarantees the active count cannot change underneath the decision. The stop decision
/// is scoped to the claiming project: a claim carries its project id, so a no-work tick only waits
/// for an in-flight pipeline that belongs to the same project. A long run in another project can
/// never hold this project's QueueEmpty stop open.
/// </para>
/// <para>
/// The active set is keyed by the exact claim, not by the task id. The identity is the project, the
/// task id, the attempt and the lease owner, the same tuple the queue's renew/requeue/block guard
/// uses. A task whose lease expired and was claimed again while the old pipeline is still alive
/// therefore has two entries: the new attempt is registered separately and completing the old one
/// removes only the old entry. The count cannot fall to zero while the newer pipeline runs, so a
/// no-work tick can never mistake that pipeline for an empty queue. Registering the exact same
/// claim twice is idempotent; <see cref="Complete"/> removes only the claim named by the
/// registration it returns.
/// </para>
/// <para>
/// The pool width is the usable roster, not a global setting. The worker reads the per-project
/// agent counts on each wake through <see cref="ISupervisorCapacity"/> and writes the sum for the
/// eligible projects here with <see cref="SetCapacity"/>. The queue itself enforces the stricter
/// per-role and per-agent limits atomically at claim time, so this total is only how many pipelines
/// the worker may open.
/// </para>
/// </remarks>
public sealed class SupervisorRunCoordinator(
    SupervisorState state,
    ILogger<SupervisorRunCoordinator>? logger = null)
{
    private readonly SemaphoreSlim _claimGate = new(1, 1);
    private readonly object _activeGate = new();
    private readonly HashSet<ClaimKey> _active = [];
    private int _capacity = 1;
    private int _reviewInFlight;

    /// <summary>The roster-derived number of pipelines the worker may keep in flight.</summary>
    public int Capacity => Volatile.Read(ref _capacity);

    /// <summary>
    /// The number of distinct claims in flight across every project. Two attempts of the same task
    /// are two claims and count twice until the older pipeline completes. This is the pool/status
    /// count; the QueueEmpty decision uses the project overload below.
    /// </summary>
    public int ActiveCount()
    {
        lock (_activeGate)
        {
            return _active.Count;
        }
    }

    /// <summary>
    /// The number of distinct claims in flight for one project. A no-work tick for that project
    /// may only stop when this is zero; another project's pipeline is not this project's work.
    /// </summary>
    public int ActiveCount(Guid projectId)
    {
        lock (_activeGate)
        {
            return _active.Count(claim => claim.ProjectId == projectId);
        }
    }

    /// <summary>Whether any claim is in flight in any project.</summary>
    public bool HasInFlight() => ActiveCount() > 0;

    /// <summary>
    /// Whether one of this project's claims is in flight. The claim gate and the registration
    /// together guarantee the answer cannot change between this check and a QueueEmpty stop while
    /// a pipeline for the same project can still claim.
    /// </summary>
    public bool HasInFlight(Guid projectId) => ActiveCount(projectId) > 0;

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

    /// <summary>
    /// The distinct task ids of every in-flight claim. A task with an old and a new claim after a
    /// lease expiry still appears once: this is the task projection the board and the drain use,
    /// while <see cref="ActiveCount()"/> stays the pipeline count.
    /// </summary>
    public IReadOnlyList<Guid> ActiveTaskIds
    {
        get
        {
            lock (_activeGate)
            {
                return _active
                    .Select(claim => claim.TaskId)
                    .Distinct()
                    .ToArray();
            }
        }
    }

    /// <summary>
    /// Sets the effective roster capacity. A non-positive value is clamped to one: a directly
    /// constructed worker or a database outage must not make the pool unusable.
    /// </summary>
    public void SetCapacity(int capacity)
    {
        var normalized = Math.Max(1, capacity);
        if (capacity != normalized)
        {
            logger?.LogWarning(
                "Supervisor capacity {Capacity} is not positive; using {Normalized}.",
                capacity,
                normalized);
        }

        Volatile.Write(ref _capacity, normalized);
        state.SetCapacity(normalized);
    }

    /// <summary>Waits for the claim gate. Every caller must release it in a finally block.</summary>
    public Task EnterClaimGateAsync(CancellationToken cancellationToken = default) =>
        _claimGate.WaitAsync(cancellationToken);

    public void ExitClaimGate() => _claimGate.Release();

    /// <summary>
    /// Registers one exact claimed attempt and returns the handle that <see cref="Complete"/> must
    /// use. The caller holds the claim gate, so the count and the stop decision cannot race a
    /// registration. Registering the same claim twice is a no-op on the count; a newer attempt of
    /// the same task is a separate entry.
    /// </summary>
    public SupervisorRunRegistration Register(TaskClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var registration = new SupervisorRunRegistration(
            claim.ProjectId,
            claim.TaskId,
            claim.Attempt,
            claim.LeaseOwner ?? string.Empty);

        var added = false;
        lock (_activeGate)
        {
            added = _active.Add(new ClaimKey(
                registration.ProjectId,
                registration.TaskId,
                registration.Attempt,
                registration.LeaseOwner ?? string.Empty));
            if (added)
            {
                state.AddActiveTask(registration.TaskId);
            }
        }

        if (!added)
        {
            logger?.LogDebug(
                "Claim for task {TaskId} attempt {Attempt} by {LeaseOwner} is already registered; the duplicate registration was ignored.",
                registration.TaskId,
                registration.Attempt,
                registration.LeaseOwner);
        }

        return registration;
    }

    /// <summary>
    /// Removes exactly the claim the registration names. A stale registration for a completed old
    /// attempt never removes the newer claim for the same task, and an unknown registration removes
    /// nothing. The task leaves the state projection only when no claim for it remains.
    /// </summary>
    public void Complete(SupervisorRunRegistration registration)
    {
        var removed = false;
        lock (_activeGate)
        {
            removed = _active.Remove(new ClaimKey(
                registration.ProjectId,
                registration.TaskId,
                registration.Attempt,
                registration.LeaseOwner ?? string.Empty));
            if (removed &&
                !_active.Any(claim => claim.TaskId == registration.TaskId))
            {
                state.RemoveActiveTask(registration.TaskId);
            }
        }

        if (!removed)
        {
            logger?.LogDebug(
                "Completion for task {TaskId} attempt {Attempt} by {LeaseOwner} is not an active supervisor claim; nothing was removed.",
                registration.TaskId,
                registration.Attempt,
                registration.LeaseOwner);
        }
    }

    private readonly record struct ClaimKey(
        Guid ProjectId,
        Guid TaskId,
        int Attempt,
        string LeaseOwner);
}

/// <summary>
/// The handle returned by <see cref="SupervisorRunCoordinator.Register"/> for one exact claim.
/// The identity is the project, the task id, the claim attempt and the lease owner. A task
/// reclaimed after a lease expiry has a different attempt, so its handle never matches the older
/// claim. The project is part of the identity so the QueueEmpty check can stay project-scoped.
/// </summary>
public readonly record struct SupervisorRunRegistration(
    Guid ProjectId,
    Guid TaskId,
    int Attempt,
    string LeaseOwner);
