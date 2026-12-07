namespace AgentAtrium.Core.Domain;

/// <summary>
/// The work-scope key convention for autonomy sessions. Tasks created by one session share
/// <c>autonomy-session:{sessionId:N}</c>, so the queue serializes them oldest-first inside the
/// session while leaving other sessions and hand-created work free to run concurrently.
/// </summary>
public static class AutonomyWorkScope
{
    public const string Prefix = "autonomy-session:";

    public static string ForSession(Guid sessionId) => $"{Prefix}{sessionId:N}";

    public static bool IsSessionScope(string? workScope) =>
        workScope is not null
        && workScope.StartsWith(Prefix, StringComparison.Ordinal)
        && TryParse(workScope, out _);

    public static bool TryParse(string? workScope, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        if (workScope is null || !workScope.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var id = workScope[Prefix.Length..];
        return Guid.TryParseExact(id, "N", out sessionId);
    }
}
