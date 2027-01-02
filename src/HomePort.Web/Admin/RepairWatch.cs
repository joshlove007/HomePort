using System.Runtime.CompilerServices;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>
/// Sees every stored settings section a change writes over while it can't be read, whichever page or route the change comes from:
/// only an Admin may, and the audit log says so (<see cref="SettingsRepair.Action"/>). A page that forgets to ask can't skip it.
/// <see cref="AdminWrite"/> and the other transactions that save settings for somebody open one and settle it before they commit.
/// </summary>
internal sealed class RepairWatch : IDisposable
{
    private static readonly ConditionalWeakTable<HomePortDb, RepairWatch> Open = [];

    private readonly HomePortDb _db;
    private readonly Dictionary<string, string> _unreadable = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _noted = new(StringComparer.Ordinal);
    private readonly List<(CurrentUser Caller, DateTime Time, string? Via)> _callers = [];

    public RepairWatch(HomePortDb db)
    {
        _db = db;
        Open.AddOrUpdate(db, this);
        db.SavingChanges += Look;
    }

    /// <summary>Who a change is made or recorded for: the admin page's or the API's caller, and whoever the audit log names.</summary>
    public static void NoteCaller(HomePortDb db, CurrentUser caller, DateTime time, string? via)
    {
        if (Open.TryGetValue(db, out var watch))
        {
            watch._callers.Add((caller, time, via));
        }
    }

    /// <summary>The page has its own entry for repairing <paramref name="section"/>.</summary>
    public static void NoteRepair(HomePortDb db, string section)
    {
        if (Open.TryGetValue(db, out var watch))
        {
            watch._noted.Add(section);
        }
    }

    /// <summary>Whether a change on <paramref name="db"/> is watched already.</summary>
    public static bool IsOpen(HomePortDb db) => Open.TryGetValue(db, out _);

    /// <summary>
    /// The sections written over so far that <paramref name="caller"/> may not, or that still can't be read, so a plan is refused at the
    /// step that does it. <see cref="SettleAsync"/> looks again.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RefusedAsync(HomePortDb db, CurrentUser caller, CancellationToken cancellationToken)
    {
        var refused = new List<string>();
        if (Open.TryGetValue(db, out var watch))
        {
            foreach (var section in watch._unreadable.Keys.Order(StringComparer.Ordinal))
            {
                if (!SettingsRepair.MayRepair(caller) || (!watch._noted.Contains(section) && !await watch.CanBeReadNowAsync(section, cancellationToken)))
                {
                    refused.Add(section);
                }
            }
        }

        return refused;
    }

    private async Task<bool> CanBeReadNowAsync(string section, CancellationToken cancellationToken) =>
        await _db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken) is not { } json ||
        SettingsCheck.CanBeRead(section, json);

    /// <summary>
    /// Before the commit: a <see cref="DamagedSettingsException"/> when something unreadable was written over by anybody but an Admin, or
    /// when nobody knows by whom, or when it still can't be read and the page didn't say so itself; else the audit entries that are missing.
    /// </summary>
    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        if (_unreadable.Count == 0)
        {
            return;
        }

        var sections = string.Join("', '", _unreadable.Keys.Order(StringComparer.Ordinal));
        if (_callers.Count == 0 || !_callers.TrueForAll(one => SettingsRepair.MayRepair(one.Caller)))
        {
            throw new DamagedSettingsException($"Only an Admin may repair '{sections}'.");
        }

        var (caller, time, via) = _callers[^1];
        foreach (var (section, json) in _unreadable.Where(one => !_noted.Contains(one.Key)).OrderBy(one => one.Key, StringComparer.Ordinal))
        {
            if (!await CanBeReadNowAsync(section, cancellationToken))
            {
                throw new DamagedSettingsException($"'{section}' can't be read after this change either.");
            }

            _db.AuditLog.Add(new AuditEntry
            {
                Time = time,
                UserId = caller.Id,
                Username = caller.Username,
                Action = SettingsRepair.Action,
                Detail = SettingsRepair.Words(section, SettingsCheck.LostFields(section, json)),
                Via = via,
            });
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public void Dispose()
    {
        _db.SavingChanges -= Look;
        Open.Remove(_db);
    }

    // As it's stored right before the first write: what the context tracks can be older.
    private void Look(object? sender, SavingChangesEventArgs e)
    {
        var names = _db.ChangeTracker.Entries<SettingsSection>()
            .Where(entry => entry.State is EntityState.Modified or EntityState.Deleted).Select(entry => entry.Entity.Name).Where(_seen.Add).ToList();
        if (names.Count == 0)
        {
            return;
        }

        foreach (var stored in _db.Settings.AsNoTracking().Where(s => names.Contains(s.Name)).Select(s => new { s.Name, s.Json }).ToList())
        {
            if (!SettingsCheck.CanBeRead(stored.Name, stored.Json))
            {
                _unreadable[stored.Name] = stored.Json;
            }
        }
    }
}
