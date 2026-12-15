namespace AgentAtrium.Web.Infrastructure;

/// <summary>Named authorization policies shared by page endpoints and HTTP APIs.</summary>
public static class AtriumPolicies
{
    /// <summary>
    /// Instance-wide administration: project settings, worker management, the hiring mechanism and
    /// account administration. Enforced on the server before a page or API can read instance data.
    /// </summary>
    public const string InstanceAdmin = "AtriumInstanceAdmin";
}
