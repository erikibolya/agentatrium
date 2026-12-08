namespace AgentAtrium.Web.Services;

/// <summary>Shared bounds for every MCP page. A client can ask for at most 200 rows at once.</summary>
public static class ReadPaging
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static (int Limit, int Offset) Normalize(int limit, int offset)
    {
        var normalizedLimit = limit switch
        {
            <= 0 => DefaultLimit,
            > MaxLimit => MaxLimit,
            _ => limit
        };

        return (normalizedLimit, Math.Max(0, offset));
    }
}
