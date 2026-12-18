using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HomePort.Tests;

/// <summary>
/// Plays an admin's save landing in the middle of a request: once armed, runs the save right after a settings section
/// was read and before the next read. Reads in one snapshot with that first read don't see the save; later ones do.
/// </summary>
internal sealed class SaveAfterSectionRead : DbCommandInterceptor
{
    private string? _section;
    private Func<Task>? _save;
    private bool _read;

    /// <summary>The save, once it started; awaited by the test to be sure it landed.</summary>
    public Task? Saved { get; private set; }

    public void Arm(string section, Func<Task> save)
    {
        (_section, _save, _read, Saved) = (section, save, false, null);
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        if (_section is not null && command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value as string == _section))
        {
            _section = null;
            _read = true;
        }

        return ValueTask.FromResult(result);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (_read && Saved is null)
        {
            _read = false;
            Saved = Task.Run(_save!, CancellationToken.None);
            // Without a snapshot the save lands now; within one it has to wait for the snapshot to end, or isn't seen.
            await Task.WhenAny(Saved, Task.Delay(1000, cancellationToken));
        }

        return result;
    }
}
