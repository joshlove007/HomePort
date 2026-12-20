using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>How a database's schema compares with this install's migrations.</summary>
internal enum SchemaAge
{
    /// <summary>The same migrations as this install.</summary>
    Same,

    /// <summary>Fewer migrations: they are applied when it's restored.</summary>
    Older,

    /// <summary>Migrations this install doesn't know: a newer HomePort made it. Refused.</summary>
    Newer,

    /// <summary>No migrations at all: not a HomePort database.</summary>
    Unknown,
}

/// <summary>
/// What a HomePort database file holds, read with plain SQL so it works for any schema
/// version: its applied migrations and row counts. Never reads a value from a row or writes anything.
/// </summary>
internal sealed record DatabaseFacts(IReadOnlyList<string> Migrations, IReadOnlyDictionary<string, long> Counts)
{
    /// <summary>Tables counted for the restore preview, in the order shown.</summary>
    public static readonly string[] CountedTables =
        ["Users", "Groups", "Tabs", "Categories", "HomepageItems", "Bookmarks", "Settings", "Secrets", "ApiTokens", "AuditLog"];

    public string? Latest => Migrations.Count > 0 ? Migrations[^1] : null;

    /// <summary>
    /// A migration as admins read it: the time its id starts with (<c>20261219202424_AddSecurityAlerts</c> is
    /// "2026-12-19 20:24"), never the class name. Null for an id that doesn't start with one.
    /// </summary>
    public static string? VersionName(string? migration) =>
        migration is { Length: >= 14 } &&
        DateTime.TryParseExact(migration[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)
            ? stamp.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : null;

    public long Count(string table) => Counts.GetValueOrDefault(table);

    public static DatabaseFacts Read(string path)
    {
        using var connection = Open(path);
        // SQLite resolves table names without case.
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var migrations = new List<string>();
        if (tables.Contains("__EFMigrationsHistory"))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT MigrationId FROM \"__EFMigrationsHistory\" ORDER BY MigrationId";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                migrations.Add(reader.GetString(0));
            }
        }

        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in CountedTables.Where(tables.Contains))
        {
            using var command = connection.CreateCommand();

            // The name is one of CountedTables, never input.
            command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            counts[table] = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new DatabaseFacts(migrations, counts);
    }

    /// <summary>The newest migration in the database at <paramref name="path"/>, or null when it can't be read.</summary>
    public static string? LatestMigration(string path)
    {
        try
        {
            return Read(path).Latest;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>Compares these migrations with <paramref name="known"/>, this build's own (in order).</summary>
    public (SchemaAge Age, int Pending) Compare(IReadOnlyCollection<string> known)
    {
        if (Migrations.Count == 0)
        {
            return (SchemaAge.Unknown, 0);
        }

        if (Migrations.Any(migration => !known.Contains(migration, StringComparer.Ordinal)))
        {
            return (SchemaAge.Newer, 0);
        }

        var pending = known.Count(migration => !Migrations.Contains(migration, StringComparer.Ordinal));
        return (pending == 0 ? SchemaAge.Same : SchemaAge.Older, pending);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            // Not read-only: a copy in WAL mode then gets its -wal and -shm files removed again when it's closed.
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }
}
