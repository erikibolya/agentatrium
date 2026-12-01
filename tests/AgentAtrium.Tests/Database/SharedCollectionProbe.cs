namespace AgentAtrium.Tests.Database;

/// <summary>
/// Records what the two classes in <see cref="DatabaseCollection"/> observe. Both classes must
/// see the same fixture instance, and the in-flight counter proves xUnit ran them one at a time.
/// </summary>
internal static class SharedCollectionProbe
{
    private sealed record FirstVisit(PostgresFixture Fixture, string ContainerId, string DatabaseName);

    private static FirstVisit? _firstVisit;
    private static int _active;
    private static int _maxActive;

    public static async Task ObserveAsync(PostgresFixture fixture)
    {
        var active = Interlocked.Increment(ref _active);
        UpdateMaxActive(active);

        try
        {
            var visit = new FirstVisit(fixture, fixture.ContainerId, fixture.DatabaseName);
            var first = Interlocked.CompareExchange(ref _firstVisit, visit, null) ?? visit;

            Assert.Same(first.Fixture, fixture);
            Assert.Equal(first.ContainerId, fixture.ContainerId);
            Assert.Equal(first.DatabaseName, fixture.DatabaseName);
            Assert.Equal(1, PostgresServer.StartCount);

            // Hold the marker across an await so an accidental parallel run would overlap.
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }

        Assert.Equal(1, Volatile.Read(ref _maxActive));
    }

    private static void UpdateMaxActive(int candidate)
    {
        int observed;
        while (candidate > (observed = Volatile.Read(ref _maxActive)))
        {
            if (Interlocked.CompareExchange(ref _maxActive, candidate, observed) == observed)
            {
                return;
            }
        }
    }
}
