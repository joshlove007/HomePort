using HomePort.Data;
using HomePort.Web.Gate;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// SQLite's journal mode for HomePort's database, read and set on a connection of its own. Only <c>WAL</c> and
/// <c>DELETE</c> are offered. Leaving WAL needs the database to itself, so idle pooled connections (and forward auth's
/// version connection, which reopens on its next check) are closed first; if something else still holds it, SQLite
/// keeps the old mode (<see cref="SetAsync"/> says which mode is in effect) or fails busy (<see cref="IsBusy"/>).
/// </summary>
internal static class DatabaseJournal
{
    public static readonly string[] Modes = ["WAL", "DELETE"];

    public static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(2);

    /// <summary>SQLITE_BUSY or SQLITE_LOCKED (another connection holds the database), including their extended codes.</summary>
    public static bool IsBusy(SqliteException exception) => (exception.SqliteErrorCode & 0xFF) is 5 or 6;

    public static Task<string> ReadAsync(HomePortDb db, CancellationToken cancellationToken) => RunAsync(db, "PRAGMA journal_mode", cancellationToken);

    /// <summary>Asks for <paramref name="mode"/> (one of <see cref="Modes"/>) and returns the mode SQLite is in afterwards.</summary>
    public static Task<string> SetAsync(IServiceProvider services, HomePortDb db, string mode, CancellationToken cancellationToken)
    {
        if (!Modes.Contains(mode, StringComparer.Ordinal))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        SqliteConnection.ClearAllPools();
        services.GetService<DatabaseVersion>()?.Dispose();
        return RunAsync(db, $"PRAGMA journal_mode = {mode}", cancellationToken);
    }

    private static async Task<string> RunAsync(HomePortDb db, string pragma, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = pragma;
        // Microsoft.Data.Sqlite retries a busy database for the whole command timeout; don't keep the request waiting.
        command.CommandTimeout = (int)BusyWait.TotalSeconds;
        return (await command.ExecuteScalarAsync(cancellationToken) as string ?? string.Empty).ToUpperInvariant();
    }
}
