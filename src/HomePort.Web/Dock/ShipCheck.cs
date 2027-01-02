namespace HomePort.Web.Dock;

/// <summary>
/// Asks SHIP again for one open list when somebody comes back to it: at once, and once more after <see cref="Again"/>,
/// because SHIP keeps an answer for 10 seconds. That's normally quiet. Only a first read that takes longer than
/// <see cref="Patience"/> shows, and for at most <see cref="Limit"/>. One round runs at a time: coming back during one never
/// puts its next read off, it only brings one more read after it when that's needed to see what was changed meanwhile.
/// Not thread-safe: a page calls it in its own turn.
/// </summary>
internal sealed class ShipCheck(Func<bool, Task<bool>> read, Func<string?> problem, Action changed, TimeProvider time, CancellationToken closed)
{
    /// <summary>Longer than SHIP keeps an answer.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(10.5);

    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    public const string Slow = "no answer yet. The list catches up when it answers.";
    public const string Busy = "HomePort was busy. It tries again by itself.";

    private bool _running;
    private long? _cameBack;

    /// <summary>The first read is taking its time.</summary>
    public bool IsSlow { get; private set; }

    /// <summary>Why the list may be out of date, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>
    /// Somebody asked to see all of <see cref="Problem"/>. Another problem starts short again, so it doesn't move the list;
    /// the same one again stays as it is, since they may be reading it.
    /// </summary>
    public bool IsWhole { get; private set; }

    public void ToggleWhole() => IsWhole = !IsWhole;

    public async Task CameBackAsync()
    {
        if (_running)
        {
            _cameBack = time.GetTimestamp();
            return;
        }

        _running = true;
        _cameBack = null;
        try
        {
            await FirstAsync();
            var (from, came) = (time.GetTimestamp(), (long?)null);
            while (true)
            {
                if (Again - time.GetElapsedTime(from) is { } wait && wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, time, closed);
                }

                (came, _cameBack) = (_cameBack, null);
                // SHIP may still have had an answer from before they came back.
                var early = came is { } at && time.GetElapsedTime(at) < Again;
                Show(slow: false, await ReadAsync(person: came is not null));
                if (_cameBack is null && !early)
                {
                    return;
                }

                from = _cameBack ?? came!.Value;
            }
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            // Nobody is looking any more.
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>HomePort read SHIP by itself. True when that took a problem away, so the list is behind.</summary>
    public bool Worked()
    {
        if (IsSlow || Problem is null || closed.IsCancellationRequested)
        {
            return false;
        }

        Show(slow: false, why: null);
        return true;
    }

    private async Task FirstAsync()
    {
        var reading = ReadAsync(person: true);
        if (!await EndsWithinAsync(reading, Patience))
        {
            Show(slow: true, Problem);
            if (!await EndsWithinAsync(reading, Limit - Patience))
            {
                Show(slow: false, Slow);
            }
        }

        Show(slow: false, await reading);
    }

    private async Task<bool> EndsWithinAsync(Task reading, TimeSpan wait)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(closed);
        var first = await Task.WhenAny(reading, Task.Delay(wait, time, over.Token));
        Stop(over);
        closed.ThrowIfCancellationRequested();
        return first == reading;
    }

    // Only ends a timer, so there's nothing to do it in the background for.
    private static void Stop(CancellationTokenSource timer) => timer.Cancel();

    /// <summary>What went wrong, or null.</summary>
    private async Task<string?> ReadAsync(bool person)
    {
        try
        {
            return await read(person) ? null : problem();
        }
        catch (Exception)
        {
            // A busy database, say. The next read is a minute away at most.
            return Busy;
        }
    }

    private void Show(bool slow, string? why)
    {
        // The read goes on without the page; what it says then is for nobody.
        closed.ThrowIfCancellationRequested();
        if ((IsSlow, Problem) != (slow, why))
        {
            IsWhole = IsWhole && why == Problem;
            (IsSlow, Problem) = (slow, why);
            changed();
        }
    }
}
