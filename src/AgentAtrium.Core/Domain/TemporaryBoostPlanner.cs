namespace AgentAtrium.Core.Domain;

/// <summary>
/// Inputs for one temporary-boost capacity decision. Every value is derived from persisted state or
/// the worker's reported OpenCode lane width; nothing here is a global hardcoded concurrency limit.
/// </summary>
/// <param name="RequestedAgents">Externalists the human asked for.</param>
/// <param name="MaxAgentsPerBoost">The hard per-boost ceiling.</param>
/// <param name="MaxTemporaryAgentsPerProject">The hard active-temporary ceiling for one project.</param>
/// <param name="ActiveTemporaryAgentsInProject">Active temporary agents already in this project.</param>
/// <param name="PermanentAgentsInProject">Permanent roster agents in this project.</param>
/// <param name="TotalPermanentAgents">Permanent roster agents across all active projects.</param>
/// <param name="ActiveTemporaryAgentsGlobal">Active temporary agents across all projects.</param>
/// <param name="WorkerLaneCapacity">
/// The worker's OpenCode lane capacity as run + review + live sessions.
/// </param>
/// <param name="ReviewerReservedLanes">
/// Lanes that a boost may never consume, so the reviewer/QA session cannot be starved.
/// </param>
/// <param name="OtherReadyProjects">
/// Other active projects with claimable work. More than zero triggers the fair-share cap.
/// </param>
public sealed record TemporaryBoostPlanningInput(
    int RequestedAgents,
    int MaxAgentsPerBoost,
    int MaxTemporaryAgentsPerProject,
    int ActiveTemporaryAgentsInProject,
    int PermanentAgentsInProject,
    int TotalPermanentAgents,
    int ActiveTemporaryAgentsGlobal,
    int WorkerLaneCapacity,
    int ReviewerReservedLanes,
    int OtherReadyProjects);

/// <summary>The transparent, repeatable result of a temporary-boost capacity decision.</summary>
public sealed record TemporaryBoostPlan(
    int RequestedAgents,
    int GrantedAgents,
    int MaxAgentsPerBoost,
    int ProjectTemporaryRemaining,
    int TotalPermanentAgents,
    int ActiveTemporaryAgentsGlobal,
    int ActiveTemporaryAgentsInProject,
    int PermanentAgentsInProject,
    int WorkerLaneCapacity,
    int ReviewerReservedLanes,
    int WorkerAvailableSlots,
    /// <summary>
    /// The extra agents this project may add beside other ready projects, or <c>null</c> when no
    /// other project has claimable work and no fair-share cap applies.
    /// </summary>
    int? FairShareLimit,
    int OtherReadyProjects,
    string? Warning)
{
    public int ExtraSlots => GrantedAgents;
    public int CappedAgents => Math.Max(0, RequestedAgents - GrantedAgents);
    public bool Capped => CappedAgents > 0;
}

/// <summary>
/// Pure and deterministic temporary-capacity policy.
/// </summary>
/// <remarks>
/// <para>
/// The policy is additive and bounded by the physical worker, not by a global compiled-in limit:
/// </para>
/// <list type="bullet">
/// <item>Reserve the reviewer/QA lane first. A boost can never take that last lane.</item>
/// <item>Subtract the permanent roster and every active temporary agent from the worker's reported
/// run + review + live capacity. A boost can only fill the remaining worker slots.</item>
/// <item>Cap each project's active temporary agents and each boost's request.</item>
/// <item>When another project has claimable work, cap this boost at this project's fair share of
/// the worker's work lanes after its permanent agents. A boosted project can therefore grow, but it
/// cannot take another ready project's guaranteed share.</item>
/// <item>When the human asks for more than the plan allows, grant the safe maximum and return a
/// human-readable warning instead of opening sessions the worker cannot serve.</item>
/// </list>
/// <para>
/// The function reads no clock, database or random source, so a test can assert the exact plan.
/// </para>
/// </remarks>
public static class TemporaryBoostPlanner
{
    public static TemporaryBoostPlan Plan(TemporaryBoostPlanningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var requested = Math.Max(0, input.RequestedAgents);
        var laneCapacity = Math.Max(0, input.WorkerLaneCapacity);
        var reviewerReserved = Math.Clamp(input.ReviewerReservedLanes, 0, laneCapacity);
        var workLanes = laneCapacity - reviewerReserved;

        var totalPermanent = Math.Max(0, input.TotalPermanentAgents);
        var activeGlobal = Math.Max(0, input.ActiveTemporaryAgentsGlobal);
        var workerAvailable = Math.Max(0, workLanes - totalPermanent - activeGlobal);

        var projectLimit = Math.Max(1, input.MaxTemporaryAgentsPerProject);
        var projectRemaining = Math.Max(
            0,
            projectLimit - Math.Max(0, input.ActiveTemporaryAgentsInProject));

        var perBoostLimit = Math.Max(1, input.MaxAgentsPerBoost);
        var otherReadyProjects = Math.Max(0, input.OtherReadyProjects);

        // Fair share is defined on the work lanes. The boosted project keeps one share and every
        // other ready project keeps one; its own permanent agents already hold part of its share.
        // Null means no fair-share cap applies, so the API never publishes a sentinel number.
        int? fairShareLimit = null;
        if (otherReadyProjects > 0)
        {
            var shareCount = otherReadyProjects + 1;
            var lanesPerProject = workLanes / shareCount;
            // The project's share is already partly filled by its permanent agents and by any
            // temporary agents it already runs. Only the remainder is available to this boost;
            // otherwise a second boost could take more than the project's fair share.
            fairShareLimit = Math.Max(
                0,
                lanesPerProject
                    - Math.Max(0, input.PermanentAgentsInProject)
                    - Math.Max(0, input.ActiveTemporaryAgentsInProject));
        }

        var limit = Math.Min(perBoostLimit, Math.Min(projectRemaining, workerAvailable));
        if (fairShareLimit is { } cap)
        {
            limit = Math.Min(limit, cap);
        }

        var granted = Math.Min(requested, Math.Max(0, limit));

        string? warning = null;
        if (granted < requested)
        {
            var reasons = new List<string>();
            if (workerAvailable < requested)
            {
                reasons.Add(
                    $"the worker has {laneCapacity} OpenCode lane(s), {reviewerReserved} reserved for review/live and " +
                    $"{totalPermanent + activeGlobal} already used by the permanent roster and active boosts, " +
                    $"leaving {workerAvailable}");
            }

            if (fairShareLimit is { } fair && fair < requested)
            {
                reasons.Add(
                    $"the fair share for this project beside {otherReadyProjects} other ready project(s) is {fair} extra agent(s)");
            }

            if (projectRemaining < requested)
            {
                reasons.Add($"this project may hold at most {projectLimit} temporary agent(s) at once");
            }

            if (perBoostLimit < requested)
            {
                reasons.Add($"one boost may request at most {perBoostLimit} externalist(s)");
            }

            warning =
                $"Capped at {granted} of {requested} externalist(s): " +
                string.Join("; ", reasons) +
                ". No additional OpenCode session is opened.";
        }

        return new TemporaryBoostPlan(
            requested,
            granted,
            perBoostLimit,
            projectRemaining,
            totalPermanent,
            activeGlobal,
            Math.Max(0, input.ActiveTemporaryAgentsInProject),
            Math.Max(0, input.PermanentAgentsInProject),
            laneCapacity,
            reviewerReserved,
            workerAvailable,
            fairShareLimit,
            otherReadyProjects,
            warning);
    }

    /// <summary>
    /// Distributes a granted total across the requested roles in request order. The created role mix
    /// always sums to the granted count; a capped boost creates the first roles first and reports
    /// the shortfall in the warning instead of silently inflating a role.
    /// </summary>
    public static IReadOnlyList<TemporaryBoostRoleAllocation> DistributeRoles(
        IReadOnlyList<TemporaryBoostRoleAllocation> requested,
        int granted)
    {
        ArgumentNullException.ThrowIfNull(requested);

        var remaining = Math.Max(0, granted);
        var result = new List<TemporaryBoostRoleAllocation>();
        foreach (var allocation in requested)
        {
            if (remaining == 0)
            {
                break;
            }

            var take = Math.Min(Math.Max(0, allocation.Agents), remaining);
            if (take == 0)
            {
                continue;
            }

            result.Add(allocation with { Agents = take });
            remaining -= take;
        }

        return result;
    }

    /// <summary>
    /// Distributes an auto boost's granted total across the roles that actually have waiting work.
    /// The roles arrive in demand order (highest priority waiting task first). Every role receives at
    /// most its own deficit and the grants go round-robin, so one busy role cannot consume the whole
    /// auto ceiling while another role still has waiting tasks and a free lane. The result never
    /// exceeds the requested deficits and sums to <paramref name="granted"/>.
    /// </summary>
    public static IReadOnlyList<TemporaryBoostRoleAllocation> DistributeDemand(
        IReadOnlyList<TemporaryBoostRoleAllocation> demand,
        int granted)
    {
        ArgumentNullException.ThrowIfNull(demand);

        var remaining = Math.Max(0, granted);
        var result = demand
            .Select(allocation => allocation with { Agents = 0 })
            .ToList();
        var caps = demand.Select(allocation => Math.Max(0, allocation.Agents)).ToArray();

        // Round-robin in demand order. The loop terminates because every pass either assigns a slot
        // or finds every role already at its deficit.
        var progress = true;
        while (remaining > 0 && progress)
        {
            progress = false;
            for (var index = 0; index < result.Count && remaining > 0; index++)
            {
                if (result[index].Agents >= caps[index])
                {
                    continue;
                }

                result[index] = result[index] with { Agents = result[index].Agents + 1 };
                remaining--;
                progress = true;
            }
        }

        return result
            .Where(allocation => allocation.Agents > 0)
            .ToArray();
    }
}
