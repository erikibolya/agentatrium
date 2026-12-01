namespace AgentAtrium.Tests.Database;

// Two classes in the same collection. xUnit must hand both the same PostgresFixture instance and
// run them sequentially; SharedCollectionProbe asserts both facts.
[Collection(DatabaseCollection.Name)]
public sealed class SharedCollectionTestsA(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public Task SameCollection_FirstClass_SeesSharedFixture() =>
        SharedCollectionProbe.ObserveAsync(Fixture);
}

[Collection(DatabaseCollection.Name)]
public sealed class SharedCollectionTestsB(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public Task SameCollection_SecondClass_SeesSharedFixture() =>
        SharedCollectionProbe.ObserveAsync(Fixture);
}
