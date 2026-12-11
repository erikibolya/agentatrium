using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Reviews;

namespace AgentAtrium.Tests.Reviews;

/// <summary>
/// Reviewer resolution is per task team: the team's own role wins, the shared role is the fallback,
/// and a role scoped to another team is never borrowed.
/// </summary>
public sealed class ReviewerRoleResolverTests
{
    private static readonly Guid TeamA = Guid.NewGuid();
    private static readonly Guid TeamB = Guid.NewGuid();

    [Fact]
    public void Resolve_PrefersTheTasksTeamRoleOverTheSharedRole()
    {
        var shared = Role("Reviewer", teamId: null);
        var teamRole = Role("Reviewer", TeamA);

        var resolved = ReviewerRoleResolver.Resolve(
            [shared, teamRole],
            TeamA,
            "Reviewer",
            "Reviewer");

        Assert.Same(teamRole, resolved);
    }

    [Fact]
    public void Resolve_FallsBackToTheSharedRoleForATeamWithoutItsOwnReviewer()
    {
        var shared = Role("Reviewer", teamId: null);
        var teamRole = Role("Reviewer", TeamA);

        var resolved = ReviewerRoleResolver.Resolve(
            [shared, teamRole],
            TeamB,
            "Reviewer",
            "Reviewer");

        Assert.Same(shared, resolved);
    }

    [Fact]
    public void Resolve_NeverUsesARoleScopedToAnotherTeam()
    {
        var teamRole = Role("Reviewer", TeamA);

        var resolved = ReviewerRoleResolver.Resolve(
            [teamRole],
            TeamB,
            "Reviewer",
            "Reviewer");

        Assert.Null(resolved);
    }

    [Fact]
    public void Resolve_FallsBackToTheSupervisorReviewerNameWhenTheProjectNameDoesNotResolve()
    {
        var fallback = Role("Quality", teamId: null);

        var resolved = ReviewerRoleResolver.Resolve(
            [fallback],
            TeamB,
            "Reviewer",
            "Quality");

        Assert.Same(fallback, resolved);
    }

    [Fact]
    public void Resolve_IgnoresCaseAndSurroundingWhitespace()
    {
        var teamRole = Role("  Reviewer  ", TeamA);

        var resolved = ReviewerRoleResolver.Resolve(
            [teamRole],
            TeamA,
            " reviewer ",
            "Reviewer");

        Assert.Same(teamRole, resolved);
    }

    private static Role Role(string name, Guid? teamId) => new()
    {
        Name = name,
        AgentName = "reviewer",
        Model = "fake/fake-model",
        SystemPrompt = "Review read only.",
        PermissionsJson = """{"edit":"deny","shell":"deny","subagent":"deny"}""",
        TeamId = teamId
    };
}
