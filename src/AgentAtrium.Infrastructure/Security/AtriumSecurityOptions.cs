namespace AgentAtrium.Infrastructure.Security;

/// <summary>
/// Authentication settings. They are deployment configuration, never hard-coded credentials:
/// the bootstrap password is supplied through an environment variable or a secret store and is
/// only used while the flag is enabled.
/// </summary>
public sealed class AtriumSecurityOptions
{
    public const string SectionName = "AgentAtrium:Security";

    /// <summary>Name of the HttpOnly cookie. The default is stable so a restart does not sign everyone out.</summary>
    public string CookieName { get; set; } = "atrium.auth";

    /// <summary>Sliding session lifetime for a normal (non-remembered) sign-in.</summary>
    public int SessionHours { get; set; } = 8;

    /// <summary>Lifetime of a persistent "remember me" cookie.</summary>
    public int RememberMeDays { get; set; } = 30;

    /// <summary>Failed attempts before the account is locked.</summary>
    public int MaxFailedAccessAttempts { get; set; } = 5;

    /// <summary>How long an account stays locked after too many failed attempts.</summary>
    public int LockoutMinutes { get; set; } = 15;

    /// <summary>
    /// True in production so the cookie is only sent over HTTPS. Development and test hosts use
    /// <c>SameAsRequest</c> so a plain HTTP loopback still works.
    /// </summary>
    public bool RequireSecureCookie { get; set; } = true;

    public AtriumBootstrapOptions BootstrapAdmin { get; set; } = new();
}

/// <summary>
/// First-boot and break-glass administrator configuration. Bootstrap creates an Admin only while
/// the account table is empty. Recovery never creates an account; it promotes and resets the
/// configured existing account, and is meant to be enabled for one deliberate start.
/// </summary>
public sealed class AtriumBootstrapOptions
{
    public bool Enabled { get; set; }

    public bool RecoveryEnabled { get; set; }

    public string? Email { get; set; }

    public string? DisplayName { get; set; } = "Administrator";

    /// <summary>Supplied from the environment or a secret store. It is never logged or committed.</summary>
    public string? Password { get; set; }
}
