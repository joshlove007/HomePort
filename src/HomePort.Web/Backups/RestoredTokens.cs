using System.Globalization;
using HomePort.Web.ApiTokens;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>
/// What a restore over an existing install does to the archive's API tokens (docs/backup.md "Restore"): one keeps working
/// only if the database being replaced still has it and hasn't revoked it, and then with at most the access it had there.
/// Otherwise a token that was revoked, cleared or deleted with its owner since the export would work again.
/// </summary>
internal static class RestoredTokens
{
    private sealed record Row(string? Scopes, string? Networks, string? Expires, string? Revoked);

    /// <summary>
    /// Goes through the tokens of <paramref name="restoredPath"/>, by their stored hash (an id can be used again), and
    /// returns how many it revoked. Neither database is open anywhere else; <paramref name="currentPath"/> is only read.
    /// </summary>
    public static int Reconcile(string restoredPath, string currentPath, DateTime now)
    {
        using var restored = Open(restoredPath, SqliteOpenMode.ReadWrite);
        var tokens = Read(restored);
        if (tokens.Count == 0)
        {
            return 0;
        }

        using var current = Open(currentPath, SqliteOpenMode.ReadOnly);
        var kept = Read(current);
        if (kept.Count == 0 && !EverHadTokens(current) && !SharesAnAccount(restored, current))
        {
            // A new server: it can't know which of them were revoked where the archive was made.
            return 0;
        }

        var revoked = 0;
        var hasNetworks = Columns(restored, "ApiTokens").Contains("AllowedNetworks");
        using var transaction = restored.BeginTransaction();
        foreach (var (hash, token) in tokens)
        {
            if (kept.GetValueOrDefault(hash) is not { Revoked: null } before || (!hasNetworks && !string.IsNullOrWhiteSpace(before.Networks)))
            {
                if (token.Revoked is null)
                {
                    Execute(restored, transaction, "UPDATE ApiTokens SET Revoked = $now WHERE TokenHash = $hash", ("$now", now), ("$hash", hash));
                    revoked++;
                }

                continue;
            }

            Execute(restored, transaction, "UPDATE ApiTokens SET Scopes = $scopes, Expires = $expires WHERE TokenHash = $hash",
                ("$scopes", Scopes(token.Scopes, before.Scopes)), ("$expires", Earlier(token.Expires, before.Expires)), ("$hash", hash));
            if (hasNetworks)
            {
                Execute(restored, transaction, "UPDATE ApiTokens SET AllowedNetworks = $networks WHERE TokenHash = $hash",
                    ("$networks", Networks(token.Networks, before.Networks)), ("$hash", hash));
            }
        }

        transaction.Commit();
        return revoked;
    }

    /// <summary>What to tell admins after <paramref name="tokens"/> tokens came back revoked.</summary>
    public static string Revoked(int tokens) =>
        tokens == 1
            ? "1 API token was revoked because it wasn't active on this server before the restore. Anything that uses it needs a new one."
            : string.Create(CultureInfo.InvariantCulture,
                $"{tokens} API tokens were revoked because they weren't active on this server before the restore. Anything that uses them needs a new one.");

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

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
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

        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TokenHash, Scopes, {(columns.Contains("AllowedNetworks") ? "AllowedNetworks" : "NULL")}, Expires, Revoked FROM ApiTokens WHERE TokenHash IS NOT NULL";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
            rows[reader.GetString(0)] = new Row(Text(1), Text(2), Text(3), Text(4));
        }

        return rows;
    }

    // Someone made tokens here and cleared the ended ones since.
    private static bool EverHadTokens(SqliteConnection current) =>
        Columns(current, "AuditLog").Contains("Action") && Any(current, "SELECT 1 FROM AuditLog WHERE Action LIKE 'apitoken.%' LIMIT 1");

    // The same account, made at the same moment, is in both: this server's own export, or one of a server it came from.
    private static bool SharesAnAccount(SqliteConnection restored, SqliteConnection current)
    {
        var accounts = Accounts(restored);
        accounts.IntersectWith(Accounts(current));
        return accounts.Count > 0;

        static HashSet<(long Id, string Created)> Accounts(SqliteConnection connection)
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

    private static bool Any(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() is not null;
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
