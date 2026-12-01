using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AgentAtrium.Tests.Database;

/// <summary>
/// Reads the mapped table list from the EF model instead of hard-coding it, so a migration that
/// adds a table (for example M2.3's ProjectLoops) is truncated by reset without another edit here.
/// </summary>
internal static class DatabaseSchema
{
    public static IReadOnlyList<MappedTable> MappedTables(IModel model) =>
        model.GetEntityTypes()
            .Select(entity => new MappedTable(entity.GetSchema(), entity.GetTableName()))
            .Where(table => !string.IsNullOrEmpty(table.Name))
            .Distinct()
            .OrderBy(table => table.Schema, StringComparer.Ordinal)
            .ThenBy(table => table.Name, StringComparer.Ordinal)
            .ToList();

    public static string BuildResetSql(IModel model)
    {
        var tables = MappedTables(model).Select(QuoteTable).ToArray();
        if (tables.Length == 0)
        {
            throw new InvalidOperationException("The Atrium model does not map any tables.");
        }

        return $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY CASCADE;";
    }

    public static string QuoteTable(MappedTable table)
    {
        if (string.IsNullOrEmpty(table.Name))
        {
            throw new ArgumentException("A mapped table must have a name.", nameof(table));
        }

        var name = QuoteIdentifier(table.Name);
        return string.IsNullOrEmpty(table.Schema)
            ? $"\"{name}\""
            : $"\"{QuoteIdentifier(table.Schema)}\".\"{name}\"";
    }

    private static string QuoteIdentifier(string identifier) => identifier.Replace("\"", "\"\"");

    public readonly record struct MappedTable(string? Schema, string? Name);
}
