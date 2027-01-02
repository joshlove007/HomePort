using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Settings;

namespace HomePort.Web.Admin;

/// <summary>Putting stored settings right that can't be read (<see cref="ReadableWhenDamaged"/>): the audit entry, and what the pages say about it.</summary>
internal static class SettingsRepair
{
    public const string Action = "settings.repair";

    /// <summary>Adds the entry while <paramref name="before"/> couldn't be read; it's written with the save itself.</summary>
    public static void Audit(HomePortDb db, CurrentUser caller, TimeProvider time, string section, ReadableWhenDamaged before, string? note = null)
    {
        if (before.Damaged)
        {
            // Every repair comes by here. Whatever the page or route asked, only an Admin decides what to do about what's lost.
            if (!MayRepair(caller))
            {
                throw new DamagedSettingsException($"Only an Admin may repair '{section}'.");
            }

            AdminAudit.Add(db, caller, time, Action, Words(section, before.Lost) + note);
            RepairWatch.NoteRepair(db, section);
        }
    }

    /// <summary>An Admin, and not a token that acts for one within limits.</summary>
    public static bool MayRepair(CurrentUser caller) => caller is { GroupId: GroupLevels.Admin, IsScopedToken: false };

    /// <summary>The audit entry's text: the section and the names of what was lost.</summary>
    public static string Words(string section, IReadOnlyCollection<string>? lost) => $"Saved '{section}' again, which couldn't be read{Listed(lost)}";

    /// <summary>" (useSsl, groups.mappings)", or nothing when nobody can tell which ones.</summary>
    public static string Listed(ReadableWhenDamaged settings) =>
        Listed(settings.Lost);

    private static string Listed(IReadOnlyCollection<string>? names) =>
        names is { Count: > 0 } lost ? $" ({string.Join(", ", lost.Order(StringComparer.Ordinal))})" : string.Empty;

    /// <summary>For a page's bar: which of its settings can't be read, by name.</summary>
    public static string? Names(params ReadOnlySpan<ReadableWhenDamaged?> settings)
    {
        SortedSet<string> names = new(StringComparer.Ordinal);
        foreach (var one in settings)
        {
            names.UnionWith(one is { Damaged: true, Lost: { } lost } ? lost : []);
        }

        return names.Count == 0 ? null : $"Not readable: {string.Join(", ", names)}.";
    }

    /// <summary>
    /// The default group for people no mapping matches, while the mappings can't be read: never one with admin rights, since nobody can
    /// tell any more whom a mapping kept out of it.
    /// </summary>
    public static int? WithoutAdmins(int? defaultGroup) => defaultGroup is { } group && GroupLevels.Allows(group, GroupLevels.CoAdmin) ? null : defaultGroup;

    /// <summary>
    /// "Set it up again": saves what can still be read of <paramref name="section"/>, with strict settings for the rest. For a
    /// page whose form doesn't show settings that can't be read.
    /// </summary>
    public static async Task<AdminError?> SetUpAgainAsync<T>(AdminCall call, string section, ConfirmGroup group, CancellationToken cancellationToken)
        where T : ReadableWhenDamaged, new()
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only Admins can set this up again.");
        }

        var store = call.Services.GetRequiredService<SettingsStore>();
        var left = await store.GetToRepairAsync<T>(section, cancellationToken);
        if (!left.Damaged)
        {
            // Somebody else did it meanwhile.
            return null;
        }

        if (await call.ConfirmAsync(group, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (left is Dock.DockApps docks)
        {
            await docks.SettleAsync(call.Db, call.Services.GetRequiredService<Hosting.HomePortOptions>(), cancellationToken);
        }

        // There's no form here to type a key again, so it stays without an address until an Admin enters both.
        var untied = CredentialBindings.IsUnknown(section, left);
        Audit(call.Db, call.Caller, call.Time, section, left, untied ? "; its address and credentials have to be entered again" : null);
        await store.SaveWholeAsync(section, untied ? CredentialBindings.WithoutAddress(section, left) : left, cancellationToken);
        return null;
    }
}
