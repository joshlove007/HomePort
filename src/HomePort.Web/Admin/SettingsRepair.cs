using HomePort.Data;
using HomePort.Web.Auth;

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
            AdminAudit.Add(db, caller, time, Action, $"Saved '{section}' again, which couldn't be read{Listed(before)}{note}");
        }
    }

    /// <summary>" (useSsl, groups.mappings)", or nothing when nobody can tell which ones.</summary>
    public static string Listed(ReadableWhenDamaged settings) =>
        settings.Lost is { Count: > 0 } lost ? $" ({string.Join(", ", lost.Order(StringComparer.Ordinal))})" : string.Empty;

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

        Audit(call.Db, call.Caller, call.Time, section, left);
        await store.SaveWholeAsync(section, left, cancellationToken);
        return null;
    }
}
