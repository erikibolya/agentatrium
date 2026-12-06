namespace AgentAtrium.Core.Domain;

/// <summary>
/// One selectable pixel character for a hired agent. The id is persisted on
/// <see cref="AgentInstance.Avatar"/>; the character row is the sprite-sheet row rendered by the
/// office canvas. Nothing about a specific agent is compiled in: every agent carries its own
/// choice, and a missing or unknown id falls back to the first look.
/// </summary>
/// <param name="Id">Stable lowercase id stored in the database.</param>
/// <param name="Name">Operator-facing name shown by the hire picker.</param>
/// <param name="Color">The lanyard/roster accent for this look.</param>
/// <param name="CharacterRow">Row in the shared character sprite sheet.</param>
/// <param name="Blurb">A short flavour line for the hire card.</param>
public sealed record AgentAvatarLook(
    string Id,
    string Name,
    string Color,
    int CharacterRow,
    string Blurb);

/// <summary>
/// The fixed catalogue of pixel characters. This is a visual palette, not agent data: which agent
/// wears which look lives on the persisted roster, never in this list.
/// </summary>
public static class AgentAvatars
{
    public const int MinCharacters = 1;

    /// <summary>Compile-time default for model defaults and the database column default.</summary>
    public const string DefaultId = "sprout";

    public static readonly IReadOnlyList<AgentAvatarLook> All =
    [
        new("sprout", "Sprout", "#b8f36b", 0, "Curious, quick to try things."),
        new("ember", "Ember", "#fbbf24", 1, "Warm, stubborn about quality."),
        new("tide", "Tide", "#67e8f9", 2, "Calm, reads everything twice.")
    ];

    public static AgentAvatarLook Default => All[0];

    /// <summary>Resolves a persisted look id, falling back to the first look for legacy rows.</summary>
    public static AgentAvatarLook Resolve(string? id) =>
        All.FirstOrDefault(avatar => string.Equals(avatar.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? Default;

    public static bool IsValid(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        All.Any(avatar => string.Equals(avatar.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The row for an unknown id is the default row, so the canvas never draws nothing.</summary>
    public static int RowFor(string? id) => Resolve(id).CharacterRow;
}
