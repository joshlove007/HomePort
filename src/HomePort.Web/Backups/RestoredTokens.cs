using System.Buffers.Text;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.ApiTokens;
using HomePort.Web.Compat;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>
/// What a restore over an existing install does to the archive's API tokens (docs/backup.md "API tokens after a restore"):
/// one keeps working only if it still worked just before, by the database being replaced, and then with at most the access
/// it had there. Otherwise a token that was revoked, cleared, or useless because its person lost access would work again.
/// None keeps working when that database can't be read, or is a fresh one on a server that isn't new.
/// </summary>
internal static class RestoredTokens
{
    private sealed record Row(
        string Name, string? Scopes, string? Networks, string? Expires, string? Revoked, long? UserId, string? Kind, string? OwnerScope, bool Trusted);

    /// <summary>A token of the archive to revoke (<paramref name="Limits"/> null), or what it's limited to.</summary>
    private sealed record Change(string Hash, Row? Limits);

    /// <summary>What will happen to the archive's tokens. <paramref name="Revoked"/>: the names of those that end now.</summary>
    internal sealed class Plan
    {
        private readonly IReadOnlyList<Change> _changes;
        private readonly bool _damaged;

        private Plan(IReadOnlyList<Change> changes, IReadOnlyList<string> revoked, bool damaged) => (_changes, Revoked, _damaged) = (changes, revoked, damaged);

        /// <summary>The names of the tokens that end now; those that had ended in the archive already aren't in it.</summary>
        public IReadOnlyList<string> Revoked { get; }

        /// <summary>What to tell admins, or null when no token ended.</summary>
        public string? Warning => Revoked.Count == 0
            ? null
            : _damaged
                ? "This server's database was damaged, so HomePort couldn't tell which API tokens still worked. " +
                  $"{Count("API token from the archive was", "API tokens from the archive were")} revoked: {Names}. {NewOnes}"
                : $"{Count("API token was", "API tokens were")} revoked because {(Revoked.Count == 1 ? "it wasn't" : "they weren't")} active on this server before the restore: {Names}. {NewOnes}";

        private string Names => ArchiveSecrets.Names([.. Revoked.Select(name => $"\"{name}\"")]);

        private string NewOnes => Revoked.Count == 1 ? "Anything that uses it needs a new one." : "Anything that uses them needs a new one.";

        private string Count(string one, string more) => string.Create(CultureInfo.InvariantCulture, $"{Revoked.Count} {(Revoked.Count == 1 ? one : more)}");

        /// <summary>
        /// Compares the tokens of <paramref name="restoredPath"/> with those of <paramref name="currentPath"/> (null when
        /// there's no database to replace), by their stored hash, since an id can be used again. Changes nothing, and is
        /// the same again after a crash. An archive that can't be read throws; a current database that can't be read
        /// doesn't stop a restore, it only ends every token.
        /// </summary>
        public static Plan Make(string restoredPath, string? currentPath, string dataPath, string archiveKeys)
        {
            using var restored = Open(restoredPath);
            var tokens = Read(restored);
            if (tokens.Count == 0)
            {
                return new Plan([], [], damaged: false);
            }

            var archive = new Signs(Accounts(restored), KeysOf(restored, archiveKeys));
            Dictionary<string, Row> kept = new(StringComparer.Ordinal);
            var damaged = false;
            try
            {
                if (currentPath is not null)
                {
                    using var current = Open(currentPath);
                    kept = Usable(current);
                    if (kept.Count == 0 && !IsKnown(current, archive.Accounts))
                    {
                        // Nothing found has to mean there's nothing, not that a damaged page hid it.
                        damaged = !IsWhole(current);
                        if (!damaged && IsNewServer(dataPath, archive))
                        {
                            return new Plan([], [], damaged: false);
                        }
                    }
                }
                else if (IsNewServer(dataPath, archive))
                {
                    return new Plan([], [], damaged: false);
                }
            }
            catch (Exception exception) when (IsUnreadable(exception))
            {
                kept = new(StringComparer.Ordinal);
                damaged = true;
            }

            var hasNetworks = Columns(restored, "ApiTokens").Contains("AllowedNetworks");
            var changes = new List<Change>();
            var revoked = new List<string>();
            foreach (var (hash, token) in tokens)
            {
                if (kept.GetValueOrDefault(hash) is { } before && (hasNetworks || string.IsNullOrWhiteSpace(before.Networks)))
                {
                    changes.Add(new Change(hash, before with
                    {
                        Scopes = Scopes(token.Scopes, before.Scopes), Expires = Earlier(token.Expires, before.Expires), Networks = Networks(token.Networks, before.Networks),
                    }));
                }
                else if (token.Revoked is null)
                {
                    changes.Add(new Change(hash, null));
                    revoked.Add(Shown(token.Name));
                }
            }

            return new Plan(changes, revoked, damaged);
        }

        /// <summary>Does it, all or nothing, to the database at <paramref name="restoredPath"/>, which isn't open anywhere else.</summary>
        public void Apply(string restoredPath, DateTime now)
        {
            if (_changes.Count == 0)
            {
                return;
            }

            using var restored = Open(restoredPath, SqliteOpenMode.ReadWrite);
            var hasNetworks = Columns(restored, "ApiTokens").Contains("AllowedNetworks");
            using var transaction = restored.BeginTransaction();
            foreach (var (hash, limits) in _changes)
            {
                if (limits is null)
                {
                    Execute(restored, transaction, "UPDATE ApiTokens SET Revoked = $now WHERE TokenHash = $hash", ("$now", now), ("$hash", hash));
                    continue;
                }

                Execute(restored, transaction, "UPDATE ApiTokens SET Scopes = $scopes, Expires = $expires WHERE TokenHash = $hash",
                    ("$scopes", limits.Scopes), ("$expires", limits.Expires), ("$hash", hash));
                if (hasNetworks)
                {
                    Execute(restored, transaction, "UPDATE ApiTokens SET AllowedNetworks = $networks WHERE TokenHash = $hash",
                        ("$networks", limits.Networks), ("$hash", hash));
                }
            }

            transaction.Commit();
        }
    }

    /// <summary>How the archive can be recognised as this server's own: its accounts, and the keys its secrets were protected with.</summary>
    private sealed record Signs(HashSet<(long Id, string Created)> Accounts, HashSet<string> Keys);

    /// <summary>
    /// Whether nothing says this server ran before with other data: it then can't know which tokens were revoked where the
    /// archive was made. Its database may be missing or fresh because someone moved the old one away, so this looks at what
    /// else is in the data folder: a key the archive's secrets were protected with, and HomePort's own copies of earlier
    /// databases. A copy that can't be read counts as a sign too.
    /// </summary>
    private static bool IsNewServer(string dataPath, Signs archive)
    {
        var keys = new DirectoryInfo(Path.Combine(dataPath, "keys"));
        if (keys.Exists && keys.EnumerateFiles("key-*.xml").Any(file => archive.Keys.Contains(file.Name)))
        {
            return false;
        }

        var backups = new DirectoryInfo(Path.Combine(dataPath, DatabaseSetup.BackupFolderName));
        var previous = new DirectoryInfo(Path.Combine(dataPath, BackupFolders.PreviousFolderName));
        IEnumerable<FileInfo> copies =
        [
            .. backups.Exists ? backups.EnumerateFiles("homeport-*.db").Where(file => DatabaseBackups.IsBackupName(file.Name)) : [],
            .. previous.Exists ? previous.EnumerateFiles(DatabaseSetup.DatabaseFileName, SearchOption.AllDirectories) : [],
        ];
        foreach (var copy in copies)
        {
            try
            {
                // Immutable: nothing writes to a copy, and SQLite then leaves no files beside it.
                using var connection = Open(new Uri(copy.FullName).AbsoluteUri + "?immutable=1");
                if (Read(connection).Count > 0 || IsKnown(connection, archive.Accounts))
                {
                    return false;
                }
            }
            catch (Exception exception) when (IsUnreadable(exception))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the database had tokens once (someone cleared the ended ones since), or has an account of the archive's (the
    /// same number, made at the same moment): the archive is its own export, or one of a server it came from.
    /// </summary>
    private static bool IsKnown(SqliteConnection connection, HashSet<(long Id, string Created)> accounts) =>
        (Columns(connection, "AuditLog").Contains("Action") && Scalar(connection, "SELECT 1 FROM AuditLog WHERE Action LIKE 'apitoken.%' LIMIT 1") is not null) ||
        Read(connection).Count > 0 || Accounts(connection).Overlaps(accounts);

    private static bool IsWhole(SqliteConnection connection) => Scalar(connection, "PRAGMA quick_check(1)") is "ok";

    private static bool IsUnreadable(Exception exception) =>
        exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException or FormatException or OverflowException;

    /// <summary>The tokens that work: not revoked, and usable with their settings and by the person they act for (<see cref="ApiTokenAuth"/>).</summary>
    private static Dictionary<string, Row> Usable(SqliteConnection current)
    {
        var tokens = Read(current);
        if (tokens.Count == 0)
        {
            return tokens;
        }

        var people = People(current);
        return tokens.Where(token => token.Value is { Revoked: null, UserId: { } owner } row && people.Contains(owner) &&
                ApiTokenAuth.SettingsRefusal(row.Kind ?? ApiToken.KindScript, row.Scopes ?? string.Empty, row.Networks, row.Trusted, Date(row.Expires) ?? DateTime.MinValue, row.OwnerScope) is null)
            .ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>The accounts a token can act for.</summary>
    private static HashSet<long> People(SqliteConnection current)
    {
        var columns = Columns(current, "Users");
        string Flag(string name) => columns.Contains(name) ? name : "0";
        var people = new HashSet<long>();
        using var command = current.CreateCommand();
        command.CommandText = $"SELECT Id, GroupId, {Flag("Locked")}, {Flag("Disabled")} FROM Users";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (ApiTokenAuth.OwnerRefusal(reader.GetInt32(1), reader.GetBoolean(2), reader.GetBoolean(3)) is null)
            {
                people.Add(reader.GetInt64(0));
            }
        }

        return people;
    }

    /// <summary>The scopes in both. None in common: what it had just before, since a token without scopes means nothing.</summary>
    private static string Scopes(string? archived, string? before)
    {
        var had = ApiTokenScopes.Parse(before ?? string.Empty);
        var both = ApiTokenScopes.Parse(archived ?? string.Empty).Intersect(had, StringComparer.Ordinal).ToList();
        return string.Join(' ', both.Count > 0 ? both : had);
    }

    /// <summary>The archive's networks when they're no wider than the ones it had just before, else those.</summary>
    private static string? Networks(string? archived, string? before) =>
        ApiTokensAdmin.NormalizeNetworks(archived) is not null && ApiTokensAdmin.NormalizeNetworks(before) is not null && !ApiTokensAdmin.NetworksWidened(before, archived)
            ? archived
            : before;

    private static string? Earlier(string? archived, string? before) =>
        Date(archived) is { } one && Date(before) is { } other && one <= other ? archived : before;

    private static DateTime? Date(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    // The name comes from an archive and goes in the log.
    private static string Shown(string name)
    {
        var text = new string([.. name.Select(c => char.IsControl(c) || c == '"' ? ' ' : c)]).Trim();
        return text.Length == 0 ? "no name" : text.Length > 60 ? text[..60] + "..." : text;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    // The columns that came later may be missing in an older database.
    private static Dictionary<string, Row> Read(SqliteConnection connection)
    {
        var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
        var columns = Columns(connection, "ApiTokens");
        if (columns.Count == 0)
        {
            return rows;
        }

        string Column(string name) => columns.Contains(name) ? name : "NULL";
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TokenHash, {Column("Name")}, Scopes, {Column("AllowedNetworks")}, Expires, Revoked, {Column("UserId")}, {Column("Kind")}, {Column("OwnerScope")}, {Column("TrustedSince")} " +
            "FROM ApiTokens WHERE TokenHash IS NOT NULL";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            rows[reader.GetString(0)] = new Row(
                Text(1) ?? string.Empty, Text(2), Text(3), Text(4), Text(5), reader.IsDBNull(6) ? null : reader.GetInt64(6), Text(7), Text(8), !reader.IsDBNull(9));
        }

        return rows;
    }

    private static HashSet<(long Id, string Created)> Accounts(SqliteConnection connection)
    {
        var found = new HashSet<(long, string)>();
        if (!Columns(connection, "Users").IsSupersetOf(["Id", "Created"]))
        {
            return found;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Created FROM Users WHERE Created IS NOT NULL";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            found.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        return found;
    }

    /// <summary>The key files the archive brought, and those its stored secrets name (Data Protection puts the key's id in front), by file name.</summary>
    private static HashSet<string> KeysOf(SqliteConnection restored, string archiveKeys)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(archiveKeys))
        {
            keys.UnionWith(Directory.EnumerateFiles(archiveKeys, "key-*.xml").Select(file => Path.GetFileName(file)));
        }

        if (!Columns(restored, "Secrets").Contains("ProtectedValue"))
        {
            return keys;
        }

        using var command = restored.CreateCommand();
        command.CommandText = "SELECT ProtectedValue FROM Secrets WHERE ProtectedValue IS NOT NULL";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var value = reader.GetString(0);
            if (Base64Url.IsValid(value, out var length) && length >= 20)
            {
                keys.Add($"key-{new Guid(Base64Url.DecodeFromChars(value).AsSpan(4, 16)):D}.xml");
            }
        }

        return keys;
    }

    private static HashSet<string> Columns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table)";
        command.Parameters.AddWithValue("$table", table);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
    }
}
