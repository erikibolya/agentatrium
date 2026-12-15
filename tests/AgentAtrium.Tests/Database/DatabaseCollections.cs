namespace AgentAtrium.Tests.Database;

/// <summary>
/// The database collection every PostgreSQL test class joins. xUnit keeps a collection's test
/// classes sequential and shares one fixture instance (and therefore one database) between them.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

// The heaviest database classes run in their own collections, each with a private database on
// the shared PostgreSQL container. This keeps the serial critical path of a full suite short
// enough that two concurrent full suites fit inside the CI verify budget. Tests inside each
// collection still run sequentially against that collection's database and reset it per test.

[CollectionDefinition(Name)]
public sealed class DatabaseCollectionA : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-a";
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollectionB : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-b";
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollectionC : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-c";
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollectionD : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-d";
}

/// <summary>
/// A deliberately separate collection used to prove that another collection running in parallel
/// gets its own database on the same container and cannot interfere with <see cref="DatabaseCollection"/>.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ParallelDatabaseCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres-parallel";
}

/// <summary>
/// A collection without a database fixture. Its test calls <see cref="PostgresServer.GetAsync"/>
/// concurrently, so it can race the first collection fixture and exercise the cold-start path.
/// </summary>
[CollectionDefinition(Name)]
public sealed class ColdStartCollection
{
    public const string Name = "postgres-cold-start";
}
