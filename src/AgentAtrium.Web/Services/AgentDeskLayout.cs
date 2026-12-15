namespace AgentAtrium.Web.Services;

/// <summary>
/// Shared desk-number policy for persisted agent rows. The unique (ProjectId, DeskIndex) index
/// covers every row, including temporary externalists that are no longer live, so retained rows
/// are parked above the reserved offset away from the permanent and active desk range.
/// </summary>
internal static class AgentDeskLayout
{
    public const int ReservedOffset = 100_000;

    public static int FirstFreeDesk(IEnumerable<int> occupied)
    {
        var used = occupied as ISet<int> ?? occupied.ToHashSet();
        var desk = 0;
        while (used.Contains(desk))
        {
            desk++;
        }

        return desk;
    }
}
