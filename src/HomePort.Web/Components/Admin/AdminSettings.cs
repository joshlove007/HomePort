namespace HomePort.Web.Components.Admin;

/// <param name="Route">The admin page.</param>
/// <param name="Card">The heading it's under, or empty.</param>
/// <param name="Label">The field's label, or empty for the card itself.</param>
/// <param name="AdminsOnly">Co-Admins may not see it, or not always.</param>
internal sealed record AdminSetting(string Route, string Card, string Label, bool AdminsOnly)
{
    /// <summary>
    /// How to get to it when it isn't on the page at first: <c>press</c> (or <c>press or edit</c> one in the list),
    /// <c>use</c> (a button that does something by itself, so it never gets the focus), <c>unfold</c>,
    /// <c>turn on</c> or <c>choose</c>, with <see cref="Through"/>. <c>at</c> is a card outside the admin pages, by its id.
    /// </summary>
    public string? How { get; init; }

    /// <summary>The button's, the panel's (or how that starts) or the other setting's name, as the page shows it.</summary>
    public string? Through { get; init; }

    /// <summary>Other words it's found by.</summary>
    public string? Words { get; init; }

    public string Name => Label.Length > 0 ? Label : Card;
}

/// <summary>
/// The card headings and field labels of the admin pages (admin-settings.txt), which Ctrl K finds. Made from the pages' source by
/// tests/HomePort.Tests/Settings/admin-settings.mjs; a test fails when a page has changed since. Names only, never what's set.
/// </summary>
internal static class AdminSettings
{
    internal static readonly IReadOnlyList<string> Ways = ["press", "press or edit", "use", "unfold", "turn on", "choose", "at"];

    public static IReadOnlyList<AdminSetting> All { get; } = Read();

    internal static AdminSetting Parse(string line) =>
        line.Split('\t') is [var route, var card, var label, .. { Length: <= 4 } rest] && (card.Length > 0 || label.Length > 0) &&
        rest.ElementAtOrDefault(0) is null or "" or "admins" && (At(rest, 1) is null) == (At(rest, 2) is null) && (At(rest, 1) is not { } how || Ways.Contains(how))
            ? new(route, card, label, At(rest, 0) is not null) { How = At(rest, 1), Through = At(rest, 2), Words = At(rest, 3) }
            : throw new InvalidDataException($"admin-settings.txt has a line that can't be read: {line}");

    private static string? At(string[] parts, int index) => parts.ElementAtOrDefault(index) is { Length: > 0 } part ? part : null;

    private static List<AdminSetting> Read()
    {
        using var reader = new StreamReader(typeof(AdminSettings).Assembly.GetManifestResourceStream("AdminSettings.txt")!);
        List<AdminSetting> all = [];
        while (reader.ReadLine() is { } line)
        {
            all.Add(Parse(line));
        }

        return all;
    }
}
