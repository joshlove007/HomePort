using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate;

/// <summary>
/// SQLite's <c>PRAGMA data_version</c>, read on a connection of its own that never writes: it changes whenever any other
/// connection commits to the database, in this process or another one (the admin and import commands), and reading it
/// touches no table. Forward auth reads it on every decision, so it only reads the shared access stamp
/// (<see cref="SharedAccessStamp.SharedSection"/>) again after something was written.
/// </summary>
/// <remarks>
/// <c>data_version</c> only means something on the connection that read it: a new connection (after
/// <see cref="Dispose"/>, which switching the journal mode does) starts counting again and may repeat a value the old one
/// gave. So the numbers this hands out keep going up across connections: the first read on a new connection is always
/// a value never given before, and forward auth reads the stamp again.
/// </remarks>
internal sealed class DatabaseVersion : IDisposable
{
    private readonly Lock _lock = new();
    private SqliteConnection? _connection;
    private long _offset;
    private long _last;

    /// <summary>The database's version as this connection sees it, opened on first use with <paramref name="db"/>'s connection string.</summary>
    public long Read(HomePortDb db)
    {
        lock (_lock)
        {
            var opened = false;
            if (_connection is null)
            {
                var connection = new SqliteConnection(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false }.ToString());
                connection.Open();
                _connection = connection;
                opened = true;
            }

            long raw;
            try
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "PRAGMA data_version";
                raw = (long)command.ExecuteScalar()!;
            }
            catch
            {
                // A failed read leaves no trustworthy baseline: drop the connection so the next read reopens it and
                // rebases, instead of reusing the old offset and possibly repeating a version already handed out.
                _connection.Dispose();
                _connection = null;
                throw;
            }

            if (opened)
            {
                _offset = _last + 1 - raw;
            }

            _last = _offset + raw;
            return _last;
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
