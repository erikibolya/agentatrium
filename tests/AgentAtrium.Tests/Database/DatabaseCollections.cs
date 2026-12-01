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
