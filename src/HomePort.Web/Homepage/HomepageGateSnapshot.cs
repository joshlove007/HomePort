using HomePort.Data;

namespace HomePort.Web.Homepage;

/// <summary>
/// The item gate again, on the same <see cref="SettingsSnapshot"/> as the settings a widget's data route loads with.
/// <see cref="HomepageGate"/> answers the request first, but it reads the item and the settings on their own, so a
/// request racing an admin's save could pass the old gate (item on, the caller's group, settings filled in) and then
/// load with the new settings. Reading the item together with the settings and checking it again closes that gap.
/// </summary>
internal static class HomepageGateSnapshot
{
    /// <summary>
    /// Reads the context's item and <paramref name="read"/> in one snapshot, then runs the gate's switch and group checks
    /// on that item and the widget's "not set up" check, <paramref name="missing"/>, on what was read.
    /// </summary>
    public static async Task<(T Saved, HomepageGateFailure? Failure)> ReadAsync<T>(HomepageWidgetContext context, Func<Task<T>> read, Func<T, string?> missing)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(missing);
        var type = context.Item.Type;
        var services = context.Services;
        var db = services.GetRequiredService<HomePortDb>();
        var widget = services.GetRequiredService<HomepageWidgets>().Find(type) ?? throw new InvalidOperationException($"No homepage widget '{type}'.");
        var (item, saved) = await SettingsSnapshot.ReadAsync(db, async () => (await HomepageGate.FindItemAsync(db, type, context.Aborted), await read()), context.Aborted);
        var failure = HomepageGate.Check(item, widget.EnabledKey, context.CallerGroupId)
            ?? (missing(saved) is { } name ? new HomepageGateFailure(StatusCodes.Status422UnprocessableEntity, $"{name} was not supplied") : null);
        return (saved, failure);
    }

    /// <summary>What a card's data throws when the gate no longer passes: answered like an app that couldn't be reached (502).</summary>
    public static HttpRequestException Changed() => new("The widget's item or settings changed during the request.");
}
