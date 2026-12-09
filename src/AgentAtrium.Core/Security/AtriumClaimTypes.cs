namespace AgentAtrium.Core.Security;

/// <summary>Claim names used by the Atrium authentication cookie.</summary>
public static class AtriumClaimTypes
{
    /// <summary>The account's current <c>SecurityStamp</c>; a mismatch invalidates the cookie.</summary>
    public const string SecurityStamp = "atrium:security_stamp";

    /// <summary>The username shown in the header and account page.</summary>
    public const string DisplayName = "atrium:display_name";

    /// <summary>True only for the account created by the environment bootstrap.</summary>
    public const string BootstrapAdmin = "atrium:bootstrap_admin";
}
