using Microsoft.Data.Sqlite;

namespace HomePort.Import;

/// <summary>
/// A consistent, private copy of an Organizr SQLite database. The source is opened read-only and copied with SQLite's
/// online backup API, which is safe even while Organizr is running (a plain file copy of a live database and its
/// write-ahead log isn't). The copy is deleted on dispose.
/// </summary>
internal sealed class OrganizrSnapshot : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _folder;

    private OrganizrSnapshot(SqliteConnection connection, string folder)
    {
        _connection = connection;
        _folder = folder;
    }

    public static OrganizrSnapshot Create(string sourcePath, string workFolder)
    {
        if (!File.Exists(sourcePath))
        {
            throw new ImportException("The Organizr database file doesn't exist.");
        }

        // The copy holds password hashes and session tokens: keep it in its own owner-only folder, gone on dispose.
        OwnerOnlyDirectory.Create(workFolder);
        var folder = OwnerOnlyDirectory.Create(Path.Combine(workFolder, $"snapshot-{Guid.NewGuid():N}"));
        var copyPath = Path.Combine(folder, "organizr.db");
        try
        {
            using (var source = Open(sourcePath, SqliteOpenMode.ReadOnly))
            using (var target = Open(copyPath, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(target);
            }

            var snapshot = new OrganizrSnapshot(Open(copyPath, SqliteOpenMode.ReadOnly), folder);
            if (!snapshot.HasTable("users") || !snapshot.HasTable("groups"))
            {
                snapshot.Dispose();
                throw new ImportException("The database has no users or groups table. Is it Organizr's database?");
            }

            return snapshot;
        }
        catch (SqliteException exception)
        {
            OwnerOnlyDirectory.Delete(folder);
            throw new ImportException("The Organizr database can't be read as SQLite. Is it the right file?", exception);
        }
    }

    public bool HasTable(string table)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// Every row of <paramref name="table"/> as column name to value (case-insensitive), or nothing when the table is
    /// missing. Reading whole rows copes with older schemas that lack newer columns.
    /// </summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> Read(string table)
    {
        if (!HasTable(table))
        {
            return [];
        }

        using var command = _connection.CreateCommand();
        // The name is one of the importer's own constants, quoted because some contain a hyphen.
        command.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        using var reader = command.ExecuteReader();
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public void Dispose()
    {
        _connection.Dispose();
        OwnerOnlyDirectory.Delete(_folder);
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
