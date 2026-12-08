namespace AgentAtrium.Supervisor;

/// <summary>One builder-slot allocation for a project at a single scheduling decision.</summary>
/// <remarks>
/// <see cref="Slots"/> is the number of builder pipelines the project may have in flight under the
/// current pool width. <see cref="Active"/> is filled in by the worker from its in-flight pipeline
/// list so the status can explain why a project is still waiting. <see cref="Eligible"/> is false
/// for a project that is no longer scheduled (paused, stopped or excluded for this pass) but still
/// holds an in-flight pipeline; those rows make the held slot visible to a human.
/// </remarks>
public sealed record SupervisorProjectShare(
    Guid ProjectId,
    int Slots,
    int Active = 0,
    bool Eligible = true)
{
    /// <summary>
    /// True when an eligible project wants a builder pipeline it does not hold yet. A project with
    /// zero slots (there are more ready projects than free slots) is waiting too: its
    /// <see cref="Slots"/> is zero, so comparing against <see cref="Slots"/> alone would report it
    /// as served. An ineligible project is never waiting; its in-flight run is simply draining.
    /// </summary>
    public bool Waiting => Eligible && Active < Math.Max(1, Slots);

    /// <summary>
    /// True when an eligible project is still finishing more pipelines than its current share (for
    /// example it held every slot while it was the only ready project and a second project has just
    /// become ready). The policy never starts another run for it until it drains back to its share;
    /// the next freed slot goes to the project that is waiting.
    /// </summary>
    public bool OverShare => Eligible && Active > Slots;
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
/// <item>A project alone may use every slot (its share is the whole eligible capacity).</item>
/// <item>With more projects than slots, the guaranteed slots and the spare slots follow a rotating
/// order: the caller passes a <c>rotationOffset</c> that points at the first project to serve, so a
/// project that waited behind older projects in one pass is first in line in the next one. After a
/// decision the worker advances the offset to the project that follows the last one it served
/// (<see cref="NextRotation"/>), so the freed slot goes to the next project in line instead of back
/// to the project that just finished. When more projects are ready than there are slots, that same
/// pointer walks the waiting projects one completion at a time instead of re-serving the head of a
/// window whose tail never gets a turn. The policy stays deterministic and repeatable, not random:
/// the same order and offset always produce the same shares. The offset defaults to zero, which is
/// the plain oldest-first order.</item>
/// <item>Pausing, stopping or excluding a project removes it from the next allocation, so its share
/// is released to the remaining projects without touching runs already in flight.</item>
/// <item>A project that is no longer eligible but still has a pipeline in flight keeps that slot
/// deducted from the capacity offered to the eligible projects. Otherwise the oldest ready project
/// could take every remaining free slot while a newer ready project waited behind a draining run.
/// </item>
/// <item>A project that filled the pool before another project became ready can still hold more
/// pipelines than its current share (<see cref="SupervisorProjectShare.OverShare"/>). Those runs
/// are never killed and the project starts nothing new; the next freed slot is offered to the
/// waiting project, so the monopoly drains away instead of renewing itself.
/// </item>
/// </list>
/// <para>
/// Callers pass eligible projects oldest-first (the selector already orders them that way). The
/// allocation is a pure function of the ordered project ids, the in-flight counts and the pool
/// capacity; nothing here reads a clock, the database or a random source, so a test can assert the
/// exact shares.
/// </para>
/// </remarks>
public static class SupervisorFairShare
{
    /// <summary>
    /// Splits the builder capacity across the ordered eligible projects. Slots held by an ineligible
    /// project's in-flight pipeline are reserved first, then the remaining capacity is divided so
    /// that every eligible project receives <c>budget / count</c> slots and the first
    /// <c>budget % count</c> projects in rotation order receive one extra. The rotation starts at
    /// <paramref name="rotationOffset"/>, which the caller moves with <see cref="NextRotation"/>
    /// after each scheduling decision so the project that waited last time is served next. When the
    /// eligible capacity is
    /// smaller than the project count, the projects outside the rotation window receive zero and
    /// stay waiting until a served project releases a slot.
    /// </summary>
    /// <param name="orderedProjectIds">Eligible projects, oldest first.</param>
    /// <param name="capacity">The roster-derived total pool width.</param>
    /// <param name="inFlightByProject">
    /// Builder pipelines currently held per project, including projects that are no longer eligible.
    /// Their slots are deducted from the capacity offered to the eligible projects and reported as
    /// ineligible rows in the returned plan.
    /// </param>
    /// <param name="rotationOffset">
    /// Position in <paramref name="orderedProjectIds"/> that receives the first guaranteed slot and
    /// the first spare slot. Zero is the plain oldest-first order; a negative value is normalised.
    /// </param>
    public static IReadOnlyList<SupervisorProjectShare> Allocate(
        IReadOnlyList<Guid> orderedProjectIds,
        int capacity,
        IReadOnlyDictionary<Guid, int>? inFlightByProject = null,
        int rotationOffset = 0)
    {
        var eligible = new HashSet<Guid>(orderedProjectIds);
        var heldByIneligible = 0;
        var ineligibleRows = new List<SupervisorProjectShare>();

        if (inFlightByProject is not null)
        {
            foreach (var (projectId, count) in inFlightByProject)
            {
                var active = Math.Max(0, count);
                if (active == 0 || eligible.Contains(projectId))
                {
                    continue;
                }

                heldByIneligible += active;
                ineligibleRows.Add(new SupervisorProjectShare(
                    projectId,
                    Slots: 0,
                    Active: active,
                    Eligible: false));
            }
        }

        // Deterministic order for the status; the eligible order is the scheduling order.
        ineligibleRows.Sort((left, right) => left.ProjectId.CompareTo(right.ProjectId));

        if (orderedProjectIds.Count == 0)
        {
            return ineligibleRows;
        }

        // Only the capacity left after the draining slots may be allocated to eligible projects.
        // A paused project's long run therefore cannot silently disappear from the split.
        var budget = Math.Max(0, capacity - heldByIneligible);
        var shares = new List<SupervisorProjectShare>(orderedProjectIds.Count + ineligibleRows.Count);
        var projectCount = orderedProjectIds.Count;
        var baseSlots = budget / projectCount;
        var remainder = budget % projectCount;

        // The rotation moves the guaranteed/spare slots across the ordered projects. Normalising
        // here keeps every caller from having to wrap the offset and makes the split repeatable.
        var offset = ((rotationOffset % projectCount) + projectCount) % projectCount;

        for (var index = 0; index < projectCount; index++)
        {
            var position = (index - offset + projectCount) % projectCount;
            shares.Add(new SupervisorProjectShare(
                orderedProjectIds[index],
                baseSlots + (position < remainder ? 1 : 0)));
        }

        shares.AddRange(ineligibleRows);
        return shares;
    }

    /// <summary>
    /// Chooses the rotation offset for the next scheduling decision: the position in
    /// <paramref name="orderedProjectIds"/> just after the project the decision served last.
    /// </summary>
    /// <remarks>
    /// Pointing at the served project's successor (rather than back at the head of the window that
    /// was just served) is what makes the rotation advance when there are more ready projects than
    /// slots. A window can contain two projects while only one slot is free; if the offset stayed
    /// at the window head, the head would win every completion and the window tail would never get a
    /// turn. Stepping past the actually served project instead walks the waiting projects one
    /// completion at a time, so every project receives a slot in turn. When the decision served
    /// nothing (the pool was already full) the offset is kept, so the project that is next in line
    /// stays next in line; a negative or overflowing offset is normalised.
    /// </remarks>
    /// <param name="orderedProjectIds">Eligible projects, oldest first.</param>
    /// <param name="lastServedProject">The project that received the last builder slot, if any.</param>
    /// <param name="rotationOffset">The offset used by the decision that just ran.</param>
    public static int NextRotation(
        IReadOnlyList<Guid> orderedProjectIds,
        Guid? lastServedProject,
        int rotationOffset = 0)
    {
        var count = orderedProjectIds.Count;
        if (count == 0)
        {
            return 0;
        }

        if (lastServedProject is { } served)
        {
            for (var index = 0; index < count; index++)
            {
                if (orderedProjectIds[index] == served)
                {
                    return (index + 1) % count;
                }
            }
        }

        return ((rotationOffset % count) + count) % count;
    }

    /// <summary>
    /// Chooses the project that should receive the next free builder pipeline, or <c>null</c> when
    /// the pool is full or no project is eligible. Among projects below their effective share the
    /// largest deficit wins; an equal deficit is broken by rotation position (the project the
    /// rotation serves first), not by the caller's oldest-first order, so a project that waited in
    /// the previous decision is not starved by an older project with the same deficit. The effective
    /// share excludes slots already held by ineligible projects, so a draining paused run cannot let
    /// the oldest eligible project take every remaining slot while a newer eligible project waits.
    /// Pass the same <paramref name="rotationOffset"/> used for the published plan so the choice and
    /// the status never disagree.
    /// </summary>
    public static Guid? ChooseNext(
        IReadOnlyList<Guid> orderedProjectIds,
        IReadOnlyDictionary<Guid, int> inFlightByProject,
        int capacity,
        int rotationOffset = 0)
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

        var shares = Allocate(orderedProjectIds, capacity, inFlightByProject, rotationOffset);
        var count = orderedProjectIds.Count;
        var offset = ((rotationOffset % count) + count) % count;
        Guid? best = null;
        var bestDeficit = 0;
        var bestPosition = int.MaxValue;

        for (var index = 0; index < count; index++)
        {
            var share = shares[index];
            if (!share.Eligible)
            {
                continue;
            }

            var active = Math.Max(0, inFlightByProject.GetValueOrDefault(share.ProjectId));
            var deficit = share.Slots - active;
            var position = (index - offset + count) % count;

            // Largest deficit wins. On a tie the rotation decides: the project that the rotation
            // serves first gets the slot, so the choice cannot fall back to the caller's
            // oldest-first order and hand the freed slot straight back to the older project.
            if (deficit > bestDeficit
                || (deficit == bestDeficit && deficit > 0 && position < bestPosition))
            {
                best = share.ProjectId;
                bestDeficit = deficit;
                bestPosition = position;
            }
        }

        if (best is not null)
        {
            return best;
        }

        // Defensive fallback: every eligible project is at (or above) its effective share yet the
        // pool still has a free slot. The least busy eligible project gets the spare, in rotation
        // order on a tie. With the effective-capacity split above this is normally unreachable.
        return orderedProjectIds
            .Select((projectId, index) => new
            {
                ProjectId = projectId,
                Position = (index - offset + count) % count,
                Active = Math.Max(0, inFlightByProject.GetValueOrDefault(projectId))
            })
            .OrderBy(row => row.Active)
            .ThenBy(row => row.Position)
            .Select(row => (Guid?)row.ProjectId)
            .First();
    }
}
