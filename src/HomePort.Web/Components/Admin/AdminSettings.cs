using System.Reflection;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// More words Ctrl K finds a setting or a card by: <c>[AdminSettingWords("Mail server (SMTP)", "relay")]</c> on its page. The
/// name is the card's heading or the field's label, as the page shows it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class AdminSettingWordsAttribute(string name, string words) : Attribute
{
    public string Name { get; } = name;

    public string Words { get; } = words;
}

/// <param name="Route">The admin page.</param>
/// <param name="Card">The heading it's under, or empty.</param>
/// <param name="Label">The field's label, or empty for the card itself.</param>
/// <param name="AdminsOnly">Co-Admins may not see it, or not always.</param>
internal sealed record AdminSetting(string Route, string Card, string Label, bool AdminsOnly)
{
    /// <summary>What <see cref="AdminSettingWordsAttribute"/> adds.</summary>
    public string? Words { get; init; }

    public string Name => Label.Length > 0 ? Label : Card;
}

/// <summary>
/// The card headings and field labels of the admin pages (admin-settings.txt), which Ctrl K finds. Made from the pages' source by
/// tests/HomePort.Tests/Settings/admin-settings.mjs; a test fails when a page has changed since. Names only, never what's set.
/// </summary>
internal static class AdminSettings
{
    /// <summary>What was added by hand, for a page's address.</summary>
    internal static ILookup<string, AdminSettingWordsAttribute> Words { get; } = typeof(AdminSettings).Assembly.GetTypes()
        .Where(type => type.IsDefined(typeof(AdminSettingWordsAttribute)))
        .SelectMany(type => type.GetCustomAttributes<Microsoft.AspNetCore.Components.RouteAttribute>().SelectMany(route =>
            type.GetCustomAttributes<AdminSettingWordsAttribute>().Select(words => (route.Template, words))))
        .ToLookup(pair => pair.Template, pair => pair.words, StringComparer.Ordinal);

    // After Words, which it reads.
    public static IReadOnlyList<AdminSetting> All { get; } = Read();

    internal static AdminSetting Parse(string line) =>
        line.Split('\t') is [var route, var card, var label, .. var rest] && (card.Length > 0 || label.Length > 0) && rest is [] or ["admins"]
            ? new(route, card, label, rest.Length > 0)
            : throw new InvalidDataException($"admin-settings.txt has a line that can't be read: {line}");

    private static List<AdminSetting> Read()
    {
        using var reader = new StreamReader(typeof(AdminSettings).Assembly.GetManifestResourceStream("AdminSettings.txt")!);
        List<AdminSetting> all = [];
        while (reader.ReadLine() is { } line)
        {
            var setting = Parse(line);
            all.Add(setting with { Words = Words[setting.Route].FirstOrDefault(words => words.Name == setting.Name)?.Words });
        }

        return all;
    }
}
