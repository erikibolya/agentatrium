namespace AgentAtrium.Core.Domain;

/// <summary>
/// Grants one human account access to one project. The pair is unique: an account has at most one
/// membership per project. An <see cref="AccountRole.Admin"/> bypasses membership and can read and
/// write every project; a <see cref="AccountRole.User"/> sees only the projects with a row here.
/// </summary>
public sealed class ProjectMembership
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    public Guid AccountId { get; set; }
    public Account Account { get; set; } = null!;

    /// <summary>
    /// When true the member may approve or reject reviewer-approved work. A member without it can
    /// still read the project and submit tasks, but the server refuses every review decision.
    /// </summary>
    public bool CanReview { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>The administrator that created the membership, when one is recorded.</summary>
    public Guid? CreatedByAccountId { get; set; }
    public Account? CreatedByAccount { get; set; }

    /// <summary>The administrator that last changed the membership, when one is recorded.</summary>
    public Guid? UpdatedByAccountId { get; set; }
    public Account? UpdatedByAccount { get; set; }
}
