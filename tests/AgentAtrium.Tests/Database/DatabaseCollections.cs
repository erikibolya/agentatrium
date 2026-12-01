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
