namespace AgentAtrium.Supervisor;

/// <summary>One builder-slot allocation for a project at a single scheduling decision.</summary>
/// <remarks>
/// <see cref="Slots"/> is the number of builder pipelines the project may have in flight under the
/// current pool width. <see cref="Active"/> is filled in by the worker from its in-flight pipeline
/// list so the status can explain why a project is still waiting.
/// </remarks>
public sealed record SupervisorProjectShare(Guid ProjectId, int Slots, int Active = 0)
{
    /// <summary>True when the project holds fewer pipelines than its share.</summary>
    public bool Waiting => Active < Slots;
}

/// <summary>
/// Deterministic cross-project fairness for the bounded supervisor pool.
/// </summary>
/// <remarks>
/// <para>
/// The pool width is the roster total (one pipeline per agent), and a single project could otherwise
/// take every slot because every pipeline used to walk the same project list from the oldest project
/// down. This policy gives each project that is eligible for a builder slot a guaranteed first slot
/// before any project receives a second one, and distributes the spare slots oldest-first:
/// </para>
/// <list type="bullet">
/// <item>A project alone may use every slot (its share is the whole capacity).</item>
/// <item>With more projects than slots, the oldest projects receive the slots first; the policy is
/// deterministic and repeatable, not random.</item>
/// <item>Pausing, stopping or excluding a project removes it from the next allocation, so its share
/// is released to the remaining projects without touching runs already in flight.</item>
/// </list>
/// <para>
/// Callers pass projects oldest-first (the selector already orders them that way). The allocation is
/// a pure function of the ordered project ids and the pool capacity; nothing here reads a clock,
/// the database or a random source, so a test can assert the exact shares.
/// </para>
/// </remarks>
public static class SupervisorFairShare
{
    /// <summary>
    /// Splits <paramref name="capacity"/> builder slots across the ordered eligible projects. Every
    /// project receives <c>capacity / count</c> slots and the first <c>capacity % count</c> projects
    /// (oldest first) receive one extra. When the capacity is smaller than the project count, the
    /// later projects receive zero and stay waiting until an older project releases a slot.
    /// </summary>
    public static IReadOnlyList<SupervisorProjectShare> Allocate(
        IReadOnlyList<Guid> orderedProjectIds,
        int capacity)
    {
        if (orderedProjectIds.Count == 0 || capacity <= 0)
        {
            return [];
        }

        var normalized = Math.Max(1, capacity);
        var baseSlots = normalized / orderedProjectIds.Count;
        var remainder = normalized % orderedProjectIds.Count;
        var shares = new SupervisorProjectShare[orderedProjectIds.Count];

        for (var index = 0; index < orderedProjectIds.Count; index++)
        {
            shares[index] = new SupervisorProjectShare(
                orderedProjectIds[index],
                baseSlots + (index < remainder ? 1 : 0));
        }

        return shares;
    }

    /// <summary>
    /// Chooses the project that should receive the next free builder pipeline, or <c>null</c> when
    /// the pool is full or no project is eligible. Among projects below their share the largest
    /// deficit wins; an equal deficit is broken by the caller's order (oldest project first). When
    /// every eligible project is already at its share but a slot is still free (a slot is held by a
    /// project that is no longer eligible), the least busy eligible project receives the spare.
    /// </summary>
    public static Guid? ChooseNext(
        IReadOnlyList<Guid> orderedProjectIds,
        IReadOnlyDictionary<Guid, int> inFlightByProject,
        int capacity)
    {
        if (orderedProjectIds.Count == 0 || capacity <= 0)
        {
            return null;
        }

        var totalInFlight = inFlightByProject.Values.Sum(value => Math.Max(0, value));
        if (totalInFlight >= capacity)
        {
            return null;
        }

        var shares = Allocate(orderedProjectIds, Math.Max(1, capacity));
        Guid? best = null;
        var bestDeficit = 0;

        for (var index = 0; index < shares.Count; index++)
        {
            var active = Math.Max(0, inFlightByProject.GetValueOrDefault(shares[index].ProjectId));
            var deficit = shares[index].Slots - active;
            if (deficit > bestDeficit)
            {
                best = shares[index].ProjectId;
                bestDeficit = deficit;
            }
        }

        if (best is not null)
        {
            return best;
        }

        // Every eligible project is at (or above) its share yet the pool still has a free slot:
        // the slot is held by a project that is no longer eligible. The least busy eligible
        // project gets the spare, oldest first on a tie.
        return orderedProjectIds
            .Select((projectId, index) => new
            {
                ProjectId = projectId,
                Index = index,
                Active = Math.Max(0, inFlightByProject.GetValueOrDefault(projectId))
            })
            .OrderBy(row => row.Active)
            .ThenBy(row => row.Index)
            .Select(row => (Guid?)row.ProjectId)
            .First();
    }
}
