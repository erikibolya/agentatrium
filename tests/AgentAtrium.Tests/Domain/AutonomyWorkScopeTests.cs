using AgentAtrium.Core.Domain;

namespace AgentAtrium.Tests.Domain;

public sealed class AutonomyWorkScopeTests
{
    [Fact]
    public void ForSession_UsesTheStablePrefixAndCompactGuid()
    {
        var sessionId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

        var scope = AutonomyWorkScope.ForSession(sessionId);

        Assert.Equal("autonomy-session:00112233445566778899aabbccddeeff", scope);
        Assert.True(scope.Length <= 120);
    }

    [Fact]
    public void TryParse_RoundTripsASessionScope()
    {
        var sessionId = Guid.NewGuid();

        Assert.True(AutonomyWorkScope.TryParse(AutonomyWorkScope.ForSession(sessionId), out var parsed));
        Assert.Equal(sessionId, parsed);
        Assert.True(AutonomyWorkScope.IsSessionScope(AutonomyWorkScope.ForSession(sessionId)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("checkout")]
    [InlineData("autonomy-session:not-a-guid")]
    [InlineData("autonomy-schedule:00112233445566778899aabbccddeeff")]
    public void TryParse_RejectsAnythingElse(string? scope)
    {
        Assert.False(AutonomyWorkScope.TryParse(scope, out var parsed));
        Assert.Equal(Guid.Empty, parsed);
        Assert.False(AutonomyWorkScope.IsSessionScope(scope));
    }
}
