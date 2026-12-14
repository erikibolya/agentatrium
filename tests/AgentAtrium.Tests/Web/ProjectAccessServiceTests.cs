using AgentAtrium.Tests.Database;
using AgentAtrium.Web.Services;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Pins the machine principal's public decision contract. The MCP surface may read the whole
/// instance, but a read decision is never an administrator or reviewer grant, so a future write
/// path cannot inherit the human bypass from it.
/// </summary>
[Collection(DatabaseCollection.Name)]
public sealed class ProjectAccessServiceTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task MachineRead_IsAllowed_WithoutTheAdminOrReviewBits()
    {
        var project = TestData.NewProject($"machine-read-{Guid.NewGuid():N}");
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }

        var access = MachineAccess();
        var decision = await access.CheckAsync(project.Id, ProjectCapability.Read);

        Assert.True(decision.Allowed);
        Assert.Equal(ProjectAccessError.None, decision.Error);
        Assert.Equal(project.Id, decision.ProjectId);
        Assert.False(decision.IsAdmin);
        Assert.False(decision.CanReview);

        // The full-instance read is carried by these two, never by the admin bit.
        Assert.Null(await access.GetVisibleProjectIdsAsync());
        Assert.False(await access.IsAdminAsync());
    }

    [Theory]
    [InlineData(ProjectCapability.SubmitTask)]
    [InlineData(ProjectCapability.ReviewDecision)]
    [InlineData(ProjectCapability.ManageProject)]
    [InlineData(ProjectCapability.HireAgent)]
    [InlineData(ProjectCapability.ManageLoop)]
    public async Task MachineWriteCapability_RemainsDenied(ProjectCapability capability)
    {
        var access = MachineAccess();
        var decision = await access.CheckAsync(Guid.NewGuid(), capability);

        Assert.False(decision.Allowed);
        Assert.NotEqual(ProjectAccessError.None, decision.Error);
        Assert.False(decision.IsAdmin);
        Assert.False(decision.CanReview);
    }

    private ProjectAccessService MachineAccess() =>
        new(Database.CreateFactory(), new FixedCurrentAccount(null, IsMachine: true));

    private sealed class FixedCurrentAccount(Guid? accountId, bool IsMachine) : ICurrentAccount
    {
        public Task<CurrentAccountIdentity?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentAccountIdentity?>(
                new CurrentAccountIdentity(accountId, IsMachine));
    }
}
