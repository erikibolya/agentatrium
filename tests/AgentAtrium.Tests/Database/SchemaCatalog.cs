using Npgsql;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Reads PostgreSQL catalogs so schema tests assert what the database actually has instead of
/// trusting the EF model. A raw partial index that the model cannot express is only real if it
/// appears in <c>pg_indexes</c>.
/// </summary>
internal static class SchemaCatalog
{
    public static async Task<bool> TableExistsAsync(
        string connectionString,
        string table,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM information_schema.tables
                WHERE table_schema = 'public' AND table_name = @table
            )
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<bool> ColumnExistsAsync(
        string connectionString,
        string table,
        string column,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = @table AND column_name = @column
            )
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", column);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<string?> ColumnDefaultAsync(
        string connectionString,
        string table,
        string column,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT column_default FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table AND column_name = @column
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", column);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull or null ? null : (string)result;
    }

    public static async Task<string?> ColumnDataTypeAsync(
        string connectionString,
        string table,
        string column,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT data_type FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table AND column_name = @column
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", column);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull or null ? null : (string)result;
    }

    public static async Task<string?> ColumnUdtNameAsync(
        string connectionString,
        string table,
        string column,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT udt_name FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table AND column_name = @column
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", column);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull or null ? null : (string)result;
    }

    public static async Task<bool> ForeignKeyExistsAsync(
        string connectionString,
        string table,
        string referencedTable,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_constraint con
                JOIN pg_class source ON source.oid = con.conrelid
                JOIN pg_class target ON target.oid = con.confrelid
                WHERE con.contype = 'f'
                  AND source.relname = @table
                  AND target.relname = @referencedTable
            )
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("referencedTable", referencedTable);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<bool> ExtensionExistsAsync(
        string connectionString,
        string extension,
        CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = @extension)";

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("extension", extension);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<bool> ColumnIsNullableAsync(
        string connectionString,
        string table,
        string column,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT is_nullable = 'YES' FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table AND column_name = @column
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("column", column);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public static async Task<IReadOnlyDictionary<string, string>> IndexesAsync(
        string connectionString,
        string table,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT indexname, indexdef FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = @table
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("table", table);

        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            indexes[reader.GetString(0)] = reader.GetString(1);
        }

        return indexes;
    }

    public static async Task<long> CountAsync(
        string connectionString,
        string quotedTable,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {quotedTable}", connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
