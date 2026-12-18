using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Components.Portal;

/// <summary>
/// Lists a personal page in the account area's section menu (<see cref="AccountShell"/>):
/// <c>@attribute [AccountLink("Sessions", "Where you're signed in", Order = 20, Icon = Icons.Material.Outlined.Devices)]</c>.
/// Add a section by adding this attribute; never edit the menu by hand.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class AccountLinkAttribute(string title, string description) : Attribute
{
    public string Title { get; } = title;

    public string Description { get; } = description;

    /// <summary>Lower comes first.</summary>
    public int Order { get; set; } = 100;

    /// <summary>An SVG icon from MudBlazor's <c>Icons</c> (the set the header uses); none when empty.</summary>
    public string Icon { get; set; } = string.Empty;
}

internal sealed record AccountLinkItem(string Title, string Description, string Href, int Order, string Icon = "");

/// <summary>Finds the account area's sections by looking for <see cref="AccountLinkAttribute"/> on routable components.</summary>
internal static class AccountLinks
{
    public static IReadOnlyList<AccountLinkItem> Items { get; } = Discover(typeof(AccountLinks).Assembly);

    internal static IReadOnlyList<AccountLinkItem> Discover(Assembly assembly) =>
        [.. assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (Link: type.GetCustomAttribute<AccountLinkAttribute>(), Route: FirstPlainRoute(type)))
            .Where(page => page.Link is not null && page.Route is not null)
            .Select(page => new AccountLinkItem(page.Link!.Title, page.Link.Description, page.Route!, page.Link.Order, page.Link.Icon))
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)];

    private static string? FirstPlainRoute(Type type) =>
        type.GetCustomAttributes<RouteAttribute>().Select(route => route.Template).FirstOrDefault(template => !template.Contains('{', StringComparison.Ordinal));
}
