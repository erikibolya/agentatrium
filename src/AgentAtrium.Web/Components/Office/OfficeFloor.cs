using AgentAtrium.Core.Domain;
using AgentAtrium.Web.Models;

namespace AgentAtrium.Web.Components.Office;

/// <summary>
/// A deterministic, presentation-only office floor derived from the persisted dashboard snapshot.
/// The floor never reads a database, never invents a task or a meeting, and the idle plan only
/// names visual activities for agents whose persisted state is <see cref="AgentState.Idle"/>.
/// </summary>
public static class OfficeFloor
{
    /// <summary>The desk grid wraps into more rows as the roster grows.</summary>
    public const int DeskColumns = 4;

    public const int IdleSlotSeconds = 12;

    public static readonly OfficeRoom MeetingRoom = new(
        "meeting",
        "MEETING",
        Decoration: true,
        Note: "Decoration. Meeting room — decoration only. AgentAtrium does not schedule or record meetings.");

    /// <summary>
    /// The approval desk's only input is the persisted <see cref="TaskCard.Status"/>: a task in
    /// <see cref="WorkItemStatus.Review"/> waits for a human. Agent states, runs and other task
    /// statuses are never counted.
    /// </summary>
    public static int ReviewCount(IEnumerable<TaskCard> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return tasks.Count(task => task.Status == WorkItemStatus.Review);
    }

    /// <summary>
    /// Builds the shared human review gate. It is deliberately not an <see cref="OfficeDesk"/> and
    /// never enters the one-desk-per-agent invariant, the agent count or the idle plan.
    /// </summary>
    public static OfficeApprovalDesk BuildApprovalDesk(
        IEnumerable<TaskCard> tasks,
        string? liveState,
        DateTimeOffset? snapshotAt)
    {
        var count = ReviewCount(tasks);
        var state = liveState is "live" or "paused" or "offline" ? liveState : "unknown";

        return new OfficeApprovalDesk(
            Id: OfficeDisplay.ApprovalId,
            Label: OfficeDisplay.ApprovalLabel,
            Subtitle: OfficeDisplay.ApprovalSubtitle,
            Count: count,
            Copy: OfficeDisplay.ApprovalCopy(count, state, snapshotAt),
            LiveState: state,
            HasRead: state is not "unknown",
            IsPaused: state == "paused");
    }

    /// <inheritdoc cref="BuildApprovalDesk(IEnumerable{TaskCard}, string?, DateTimeOffset?)"/>
    public static OfficeApprovalDesk BuildApprovalDesk(
        DashboardSnapshot snapshot,
        string? liveState,
        DateTimeOffset? snapshotAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BuildApprovalDesk(snapshot.Tasks, liveState, snapshotAt);
    }

    private static readonly OfficeIdleActivity[] NonTableTennisActivities =
    [
        OfficeIdleActivity.Coffee,
        OfficeIdleActivity.LoungeNewspaper,
        OfficeIdleActivity.Fridge,
        OfficeIdleActivity.WaterCooler,
        OfficeIdleActivity.WindowGaze
    ];

    /// <summary>Builds exactly one desk per agent, ordered by <see cref="AgentCard.DeskIndex"/>.</summary>
    public static IReadOnlyList<OfficeDesk> BuildDesks(IEnumerable<AgentCard> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);

        var ordered = agents
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToList();

        var idlePlans = BuildIdlePlans(
            ordered.Where(agent => agent.State == AgentState.Idle).ToList());

        var columns = ordered.Count == 0
            ? 0
            : Math.Min(DeskColumns, ordered.Count);
        var desks = new List<OfficeDesk>(ordered.Count);

        for (var seat = 0; seat < ordered.Count; seat++)
        {
            var agent = ordered[seat];
            var row = columns == 0 ? 0 : seat / columns;
            var column = columns == 0 ? 0 : seat % columns;
            var idle = idlePlans.TryGetValue(agent.Id, out var plan) ? plan : null;

            desks.Add(new OfficeDesk(
                Seat: seat,
                Row: row,
                Column: column,
                DeskIndex: agent.DeskIndex,
                AgentId: agent.Id,
                Name: agent.Name,
                Role: agent.Role,
                Avatar: agent.Avatar,
                State: agent.State,
                AtDesk: agent.State != AgentState.Idle,
                Pose: PoseFor(agent.State),
                Task: agent.CurrentTask,
                Temporary: agent.IsTemporary,
                Idle: idle,
                TeamId: agent.TeamId,
                TeamName: agent.TeamName,
                TeamColor: agent.TeamColor));
        }

        return desks;
    }

    /// <summary>
    /// Seeds an idle schedule from the stable agent id plus its persisted state epoch. Idle agents
    /// are paired in desk order for table tennis; a lone idle agent never gets the paired activity.
    /// The phase anchor is shared by the current roster so rank-shifted activities do not drift
    /// apart when two agents changed state at different times.
    /// </summary>
    public static IReadOnlyDictionary<Guid, OfficeIdlePlan> BuildIdlePlans(
        IReadOnlyList<AgentCard> idleAgents)
    {
        ArgumentNullException.ThrowIfNull(idleAgents);

        var ordered = idleAgents
            .Where(agent => agent.State == AgentState.Idle)
            .OrderBy(agent => agent.DeskIndex)
            .ThenBy(agent => agent.Id)
            .ToList();

        var plans = new Dictionary<Guid, OfficeIdlePlan>(ordered.Count);
        var rosterSeed = StableHash(string.Join("|", ordered.Select(SeedBase)));
        var tennisSlot = (int)(rosterSeed % (ulong)(NonTableTennisActivities.Length + 1));
        var anchorMilliseconds = ordered.Count == 0
            ? 0
            : ordered.Max(agent => agent.StateChangedAt?.ToUnixTimeMilliseconds() ?? 0);
        var used = new HashSet<OfficeIdleActivity>[NonTableTennisActivities.Length + 1];
        for (var slot = 0; slot < used.Length; slot++)
        {
            used[slot] = [];
        }

        for (var index = 0; index < ordered.Count; index++)
        {
            var agent = ordered[index];
            var paired = index + 1 < ordered.Count && index % 2 == 0;
            var partner = paired ? ordered[index + 1] : null;
            var pairedAsSecond = index % 2 == 1;

            // The seed chooses the agent's rotation; a +1 probe keeps concurrent agents on
            // different activities without making the plan depend on dictionaries or clocks.
            var rotation = (int)(StableHash(SeedBase(agent)) % (ulong)NonTableTennisActivities.Length);
            var slots = BuildSlots(rotation, paired || pairedAsSecond, tennisSlot);
            for (var probe = 0; probe < NonTableTennisActivities.Length && Collides(slots, used); probe++)
            {
                rotation = (rotation + 1) % NonTableTennisActivities.Length;
                slots = BuildSlots(rotation, paired || pairedAsSecond, tennisSlot);
            }

            for (var slot = 0; slot < slots.Count; slot++)
            {
                if (slots[slot] != OfficeIdleActivity.TableTennis)
                {
                    used[slot].Add(slots[slot]);
                }
            }

            var partnerId = partner?.Id
                ?? (pairedAsSecond ? ordered[index - 1].Id : (Guid?)null);

            plans[agent.Id] = CreatePlan(agent, slots, partnerId, anchorMilliseconds);
        }

        return plans;
    }

    public static string PoseFor(AgentState state) => state switch
    {
        AgentState.Working => "working",
        AgentState.Thinking => "thinking",
        AgentState.WaitingForApproval => "waiting",
        AgentState.Error => "error",
        AgentState.Done => "done",
        AgentState.Offline => "offline",
        _ => "idle"
    };

    public static string LabelFor(OfficeIdleActivity activity) => activity switch
    {
        OfficeIdleActivity.Coffee => "Coffee in the kitchen",
        OfficeIdleActivity.LoungeNewspaper => "Newspaper in the lounge",
        OfficeIdleActivity.Fridge => "Raiding the fridge",
        OfficeIdleActivity.TableTennis => "Table tennis",
        OfficeIdleActivity.WaterCooler => "Water cooler break",
        OfficeIdleActivity.WindowGaze => "Watching the street",
        _ => activity.ToString()
    };

    public static string IdFor(OfficeIdleActivity activity) => activity switch
    {
        OfficeIdleActivity.Coffee => "coffee",
        OfficeIdleActivity.LoungeNewspaper => "lounge",
        OfficeIdleActivity.Fridge => "fridge",
        OfficeIdleActivity.TableTennis => "tableTennis",
        OfficeIdleActivity.WaterCooler => "waterCooler",
        OfficeIdleActivity.WindowGaze => "windowGaze",
        _ => activity.ToString().ToLowerInvariant()
    };

    private static OfficeIdlePlan CreatePlan(
        AgentCard agent,
        IReadOnlyList<OfficeIdleActivity> activities,
        Guid? partnerAgentId,
        long anchorMilliseconds)
    {
        var slots = activities
            .Select(activity => new OfficeIdleSlot(IdFor(activity), LabelFor(activity), activity))
            .ToList();

        return new OfficeIdlePlan(
            Seed: StableHash(SeedBase(agent)).ToString("x16"),
            EpochMilliseconds: anchorMilliseconds,
            SlotSeconds: IdleSlotSeconds,
            Slots: slots,
            PartnerAgentId: partnerAgentId);
    }

    private static bool Collides(
        IReadOnlyList<OfficeIdleActivity> slots,
        HashSet<OfficeIdleActivity>[] used)
    {
        for (var slot = 0; slot < slots.Count; slot++)
        {
            if (slots[slot] != OfficeIdleActivity.TableTennis &&
                used[slot].Contains(slots[slot]))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<OfficeIdleActivity> BuildSlots(
        int rotation,
        bool paired,
        int tennisSlot)
    {
        // Every idle agent walks the same five solo activities in a seed-shifted rotation. That
        // keeps the floor readable: agents with different rotations do different things at the
        // same time. A pair shares the deterministic table-tennis slot; a lone agent never gets it.
        var activities = new List<OfficeIdleActivity>(6);
        var nonTennisIndex = 0;

        for (var slot = 0; slot < NonTableTennisActivities.Length + 1; slot++)
        {
            if (paired && slot == tennisSlot)
            {
                activities.Add(OfficeIdleActivity.TableTennis);
                continue;
            }

            activities.Add(NonTableTennisActivities[(rotation + nonTennisIndex) % NonTableTennisActivities.Length]);
            nonTennisIndex++;
        }

        return activities;
    }

    private static string SeedBase(AgentCard agent) =>
        $"{agent.Id:N}|{agent.State}|{agent.StateChangedAt?.ToUniversalTime().Ticks ?? 0}";

    private static ulong StableHash(string value)
    {
        // FNV-1a 64: stable across processes and platforms, unlike string.GetHashCode.
        var hash = 14695981039346656037UL;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }

        return hash;
    }
}

public enum OfficeIdleActivity
{
    Coffee,
    LoungeNewspaper,
    Fridge,
    TableTennis,
    WaterCooler,
    WindowGaze
}

public sealed record OfficeIdleSlot(string Id, string Label, OfficeIdleActivity Activity);

public sealed record OfficeIdlePlan(
    string Seed,
    long EpochMilliseconds,
    int SlotSeconds,
    IReadOnlyList<OfficeIdleSlot> Slots,
    Guid? PartnerAgentId);

public sealed record OfficeDesk(
    int Seat,
    int Row,
    int Column,
    int DeskIndex,
    Guid AgentId,
    string Name,
    string Role,
    string Avatar,
    AgentState State,
    bool AtDesk,
    string Pose,
    string? Task,
    bool Temporary,
    OfficeIdlePlan? Idle,
    Guid? TeamId = null,
    string? TeamName = null,
    string? TeamColor = null);

public sealed record OfficeRoom(string Id, string Label, bool Decoration, string Note);

/// <summary>
/// The shared human review gate. <see cref="Count"/> is exactly the persisted number of tasks in
/// <see cref="WorkItemStatus.Review"/>; the desk never approves, rejects, merges or invents one.
/// </summary>
public sealed record OfficeApprovalDesk(
    string Id,
    string Label,
    string Subtitle,
    int Count,
    string Copy,
    string LiveState,
    bool HasRead,
    bool IsPaused);
