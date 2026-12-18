using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate;

/// <summary>
/// SQLite's <c>PRAGMA data_version</c>, read on a connection of its own that never writes: it changes whenever any other
/// connection commits to the database, in this process or another one (the admin and import commands), and reading it
/// touches no table. Forward auth reads it on every decision, so it only reads the shared access stamp
/// (<see cref="AccessGeneration.SharedSection"/>) again after something was written.
/// </summary>
internal sealed class DatabaseVersion : IDisposable
{
    private readonly Lock _lock = new();
    private SqliteConnection? _connection;

    /// <summary>The database's version as this connection sees it, opened on first use with <paramref name="db"/>'s connection string.</summary>
    public long Read(HomePortDb db)
    {
        lock (_lock)
        {
            if (_connection is null)
            {
                var connection = new SqliteConnection(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false }.ToString());
                connection.Open();
                _connection = connection;
            }

            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA data_version";
            return (long)command.ExecuteScalar()!;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}
