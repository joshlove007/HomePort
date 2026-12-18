using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Components.Portal;

/// <summary>
/// Lists a personal page on the <c>/account</c> hub: <c>@attribute [AccountLink("Sessions", "Where you're signed in", Order = 20)]</c>.
/// Add a page to the hub by adding this attribute; never edit the hub by hand.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
internal sealed class AccountLinkAttribute(string title, string description) : Attribute
{
    public string Title { get; } = title;

    public string Description { get; } = description;

    /// <summary>Lower comes first.</summary>
    public int Order { get; set; } = 100;
}

internal sealed record AccountLinkItem(string Title, string Description, string Href, int Order);

/// <summary>Finds the account hub's links by looking for <see cref="AccountLinkAttribute"/> on routable components.</summary>
internal static class AccountLinks
{
    public static IReadOnlyList<AccountLinkItem> Items { get; } = Discover(typeof(AccountLinks).Assembly);

    internal static IReadOnlyList<AccountLinkItem> Discover(Assembly assembly) =>
        [.. assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && !type.IsAbstract)
            .Select(type => (Link: type.GetCustomAttribute<AccountLinkAttribute>(), Route: FirstPlainRoute(type)))
            .Where(page => page.Link is not null && page.Route is not null)
            .Select(page => new AccountLinkItem(page.Link!.Title, page.Link.Description, page.Route!, page.Link.Order))
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Title, StringComparer.OrdinalIgnoreCase)];

    private static string? FirstPlainRoute(Type type) =>
        type.GetCustomAttributes<RouteAttribute>().Select(route => route.Template).FirstOrDefault(template => !template.Contains('{', StringComparison.Ordinal));
}
