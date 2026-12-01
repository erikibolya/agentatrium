namespace AgentAtrium.Tests.Database;

/// <summary>
/// Deliberately has no collection fixture, so xUnit may schedule it before or alongside the first
/// database fixture. If it wins the race, these concurrent lookups perform the cold container
/// start; if the fixture wins, they exercise the already-started fast path. Both must return the
/// same fully initialized handle.
/// </summary>
[Collection(ColdStartCollection.Name)]
public sealed class PostgresServerColdStartTests
{
    [Fact]
    public async Task ConcurrentLookups_ReturnOneFullyInitializedHandle()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                return await PostgresServer.GetAsync();
            }))
            .ToArray();

        start.SetResult();
        var handles = await Task.WhenAll(lookups);

        Assert.Equal(1, PostgresServer.StartCount);
        Assert.All(handles, handle =>
        {
            Assert.Same(handles[0], handle);
            Assert.False(string.IsNullOrEmpty(handle.ContainerId));
            Assert.False(string.IsNullOrEmpty(handle.AdminConnectionString));
        });
    }
}
