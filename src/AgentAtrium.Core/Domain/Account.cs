namespace AgentAtrium.Core.Domain;

/// <summary>
/// A first-party human account. Only the password hash is stored; the plaintext password never
/// leaves the request. The security stamp is reissued on every password change and sign-out-all
/// so existing cookies stop validating.
/// </summary>
public sealed class Account
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The address the account was registered with, trimmed and with the original casing.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Lower-invariant email used for lookup and the unique index. It is the only email column the
    /// sign-in path queries.
    /// </summary>
    public string NormalizedEmail { get; set; } = string.Empty;

    /// <summary>ASP.NET Core Identity PBKDF2 password hash. Never a plaintext password.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Opaque random value copied into the authentication cookie and checked on every request.</summary>
    public string SecurityStamp { get; set; } = string.Empty;

    public AccountRole Role { get; set; } = AccountRole.User;

    /// <summary>
    /// Set only by the environment/configuration bootstrap. It marks the account that owns the
    /// pre-authentication projects and tasks, and it is never assigned by open registration.
    /// </summary>
    public bool IsBootstrapAdmin { get; set; }

    public int AccessFailedCount { get; set; }

    public DateTimeOffset? LockoutEnd { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastLoginAt { get; set; }

    public DateTimeOffset? PasswordChangedAt { get; set; }

    /// <summary>
    /// Set by an administrator to stop the account signing in. The row, its projects, tasks and run
    /// history stay intact; only the sign-in and the cookie are revoked. Reactivating clears it.
    /// </summary>
    public DateTimeOffset? DeactivatedAt { get; set; }

    /// <summary>The administrator that deactivated the account.</summary>
    public Guid? DeactivatedByAccountId { get; set; }
    public Account? DeactivatedByAccount { get; set; }

    /// <summary>When an administrator last changed the global role.</summary>
    public DateTimeOffset? RoleChangedAt { get; set; }

    /// <summary>The administrator that last changed the global role.</summary>
    public Guid? RoleChangedByAccountId { get; set; }
    public Account? RoleChangedByAccount { get; set; }

    public bool IsActive => DeactivatedAt is null;

    /// <summary>Projects this account may access as a regular user. Administrators bypass this list.</summary>
    public List<ProjectMembership> ProjectMemberships { get; set; } = [];
}

/// <summary>The two account roles in the authentication foundation. Project permissions follow later.</summary>
public enum AccountRole
{
    User = 0,
    Admin = 1
}
