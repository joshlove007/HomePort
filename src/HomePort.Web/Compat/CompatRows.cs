using System.Globalization;
using System.Text;
using HomePort.Data;
using HomePort.Web.Tabs;

namespace HomePort.Web.Compat;

/// <summary>
/// HomePort rows in Organizr's column names (docs/spec/api/tabs.md, users-groups.md). 0/1 columns are always integers.
/// Organizr stores names HTML-escaped; HomePort stores them as typed and escapes them here so compat clients see the same.
/// Password hashes, Plex tokens and 2FA secrets are never part of a row.
/// </summary>
internal static class CompatRows
{
    public static object Tab(Tab tab, TabUrlContext? variables = null) => new
    {
        id = tab.Id,
        order = tab.Order,
        category_id = tab.CategoryId,
        name = Escape(tab.Name),
        url = variables is null ? tab.Url : TabUrls.Substitute(tab.Url, variables),
        url_local = variables is null ? tab.LocalUrl : TabUrls.Substitute(tab.LocalUrl, variables),
        @default = Bit(tab.IsDefault),
        enabled = Bit(tab.Enabled),
        group_id = tab.GroupId,
        group_id_max = tab.GroupIdMax,
        add_to_admin = Bit(tab.AddToAdmin),
        image = tab.Image,
        type = (int)tab.Type,
        splash = Bit(tab.Splash),
        ping = Bit(tab.Ping),
        ping_url = tab.PingUrl,
        timeout = (int)tab.Timeout,
        timeout_ms = tab.TimeoutMs,
        preload = Bit(tab.Preload),
    };

    public static object Category(Category category) => new
    {
        id = category.Id,
        order = category.Order,
        category = Escape(category.Name),
        category_id = category.CategoryId,
        image = category.Image,
        @default = Bit(category.IsDefault),
    };

    /// <summary>HomePort has no separate row id for groups: <c>id</c> and <c>group_id</c> are both the level.</summary>
    public static object Group(Group group) => new
    {
        id = group.Id,
        group = Escape(group.Name),
        group_id = group.Id,
        image = group.Image,
        @default = Bit(group.IsDefault),
    };

    /// <summary>
    /// <c>group</c> is derived from the current group, so it's never stale after a rename. A Gravatar picture is null
    /// while <paramref name="gravatar"/> (<see cref="Users.Avatars.Gravatar"/>) is off.
    /// </summary>
    public static object User(User user, string? groupName, bool gravatar) => new
    {
        id = user.Id,
        username = Escape(user.Username),
        email = user.Email,
        group = groupName is null ? null : Escape(groupName),
        group_id = user.GroupId,
        locked = Bit(user.Locked),
        image = Escape(Users.Avatars.Gravatar.Visible(user.Image, gravatar)),
        register_date = user.Created.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        auth_service = "internal",
    };

    public static int Bit(bool value) => value ? 1 : 0;

    /// <summary>What PHP's htmlspecialchars does with its defaults: only &amp; &lt; &gt; and both quotes.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
    public static string? Escape(string? value)
    {
        if (value is null || value.AsSpan().IndexOfAny("&<>\"'") < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#039;",
                _ => c.ToString(),
            });
        }

        return builder.ToString();
    }
}
