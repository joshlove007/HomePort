namespace HomePort.Web.Connect;

/// <summary>
/// Audit entries that couldn't be written, tried again on their own: a few at once, further and further apart, and for
/// <see cref="ShipConnectAttempts.KeptFor"/> at most. Only in memory.
/// </summary>
internal sealed class AuditLater(TimeProvider time)
{
    /// <summary>More than attempts can end in a row with, so somebody who starts many can't fill the memory with them.</summary>
    public const int Max = 64;

    private static readonly TimeSpan[] Waits =
    [
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        .. Enumerable.Repeat(TimeSpan.FromMinutes(5), 11),
    ];

    private readonly Lock _lock = new();
    private readonly List<Task> _waiting = [];

    /// <summary>The ones still being tried.</summary>
    public IReadOnlyList<Task> Waiting
    {
        get
        {
            lock (_lock)
            {
                return [.. _waiting];
            }
        }
    }

    /// <param name="write">Writes it, or throws.</param>
    /// <param name="givenUp">Called when it's never going to be written.</param>
    public void Add(Func<Task> write, Action givenUp)
    {
        lock (_lock)
        {
            _waiting.RemoveAll(task => task.IsCompleted);
            if (_waiting.Count < Max)
            {
                // Without the request it came from: that's over before this is.
                using (ExecutionContext.SuppressFlow())
                {
                    _waiting.Add(Task.Run(() => TryAsync(write, givenUp)));
                }

                return;
            }
        }

        givenUp();
    }

    private async Task TryAsync(Func<Task> write, Action givenUp)
    {
        foreach (var wait in Waits)
        {
            await Task.Delay(wait, time);
            try
            {
                await write();
                return;
            }
            catch (ObjectDisposedException)
            {
                // HomePort is stopping.
                break;
            }
            catch (Exception)
            {
                // Most likely the database still can't be written. The next time may do.
            }
        }

        givenUp();
    }
}
