using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class DatabaseResetTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    [Fact]
    public async Task ResetAsync_RemovesInsertedProject()
    {
        await using (var db = Database.CreateDbContext())
        {
            db.Projects.Add(TestData.NewProject("reset-probe"));
            await db.SaveChangesAsync();
            Assert.Equal(1, await db.Projects.CountAsync());
        }

        await Database.ResetAsync();

        await using var verify = Database.CreateDbContext();
        Assert.Equal(0, await verify.Projects.CountAsync());
    }

    [Fact]
    public async Task ResetAsync_EmptiesEveryTableInTheModel()
    {
        await Database.SeedAsync();

        IReadOnlyList<DatabaseSchema.MappedTable> tables;
        await using (var seeded = Database.CreateDbContext())
        {
            tables = DatabaseSchema.MappedTables(seeded.Model);
            Assert.NotEmpty(tables);
            Assert.NotEmpty(await seeded.Projects.ToListAsync());

            var resetSql = DatabaseSchema.BuildResetSql(seeded.Model);
            foreach (var table in tables)
            {
                Assert.Contains(DatabaseSchema.QuoteTable(table), resetSql);
            }
        }

        await Database.ResetAsync();

        await using var verify = Database.CreateDbContext();
        await using var connection = new NpgsqlConnection(Database.ConnectionString);
        await connection.OpenAsync();

        foreach (var table in tables)
        {
            Assert.Equal(0, await CountRowsAsync(connection, table));
        }
    }

    private static async Task<long> CountRowsAsync(NpgsqlConnection connection, DatabaseSchema.MappedTable table)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM {DatabaseSchema.QuoteTable(table)}",
            connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
