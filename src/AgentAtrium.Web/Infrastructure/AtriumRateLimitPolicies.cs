namespace AgentAtrium.Web.Infrastructure;

public static class AtriumRateLimitPolicies
{
    /// <summary>Applied to the auth form endpoints; the partition is the caller's IP address.</summary>
    public const string Auth = "atrium-auth";
}
