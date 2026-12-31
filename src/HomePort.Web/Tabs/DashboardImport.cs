using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using Microsoft.EntityFrameworkCore;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace HomePort.Web.Tabs;

/// <summary>A link read from another dashboard: what would become a tab.</summary>
internal sealed record DashboardLink(string Name, string Url, string Category, string Image);

/// <summary>
/// Reads the links of another dashboard (Homepage's services.yaml, Dashy's conf.yml or a Homarr 0.x JSON config) and adds
/// the chosen ones as tabs that open in a new window. Widgets and anything that isn't an http or https link are left out.
/// </summary>
internal static class DashboardImport
{
    public const int MaxLength = 512 * 1024;

    /// <summary>What fits in the page's text box: a paste crosses the circuit in one message.</summary>
    public const int MaxPasteLength = 100_000;
    public const int MaxLinks = 500;
    private const int MaxDepth = 5;

    public static (IReadOnlyList<DashboardLink> Links, string? Error) Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ([], "Paste the other dashboard's configuration first.");
        }

        if (text.Length > MaxLength)
        {
            return ([], "That's larger than 512 KB.");
        }

        var links = new List<DashboardLink>();
        try
        {
            if (!TryHomarr(text, links))
            {
                // Aliases let a few lines stand for billions of nodes, which would tie up a server thread.
                var parser = new Parser(new StringReader(text));
                while (parser.MoveNext())
                {
                    if (parser.Current is YamlDotNet.Core.Events.AnchorAlias)
                    {
                        return ([], "YAML aliases (*name) aren't supported. Write those entries out and try again.");
                    }
                }

                var yaml = new YamlStream();
                yaml.Load(new StringReader(text));
                switch (yaml.Documents.FirstOrDefault()?.RootNode)
                {
                    case YamlSequenceNode groups:
                        Homepage(groups, string.Empty, 0, links);
                        break;
                    case YamlMappingNode dashy:
                        Dashy(dashy, links);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or YamlException or InvalidOperationException or ArgumentException)
        {
            return ([], "That isn't valid JSON or YAML.");
        }

        return links.Count switch
        {
            0 => ([], "No links found. Paste Homepage's services.yaml, Dashy's conf.yml or a Homarr config file."),
            > MaxLinks => ([], $"That has more than {MaxLinks} links."),
            _ => (links, null),
        };
    }

    /// <summary>
    /// Adds the links as tabs for <paramref name="groupId"/> and above, making the categories they name. Run it inside a
    /// write transaction: it stops at the first link that breaks a tab rule. <paramref name="confirm"/> runs once when any
    /// leads to a new site (<see cref="TabSites"/>).
    /// </summary>
    public static async Task<AdminError?> AddAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, IReadOnlyList<DashboardLink> links, int groupId,
        HomePortOptions options, Func<CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken)
    {
        if (groupId != GroupLevels.AnySignedIn && !await db.Groups.AnyAsync(g => g.Id == groupId, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose who sees the new tabs.");
        }

        // Once for all of them, before the first makes its site a known one.
        if (await TabSites.CheckAsync(db, options, [.. links.Select(link => link.Url)], confirm, cancellationToken) is { } refused)
        {
            return refused;
        }

        var categories = await db.Categories.ToListAsync(cancellationToken);
        foreach (var link in links)
        {
            var tab = await TabRules.NewForEditorAsync(db, cancellationToken);
            (tab.Name, tab.Url, tab.Image, tab.Type, tab.GroupId) = (link.Name, link.Url, link.Image, TabType.NewWindow, groupId);
            if (link.Category.Length > 0)
            {
                var category = categories.FirstOrDefault(c => string.Equals(c.Name, link.Category, StringComparison.OrdinalIgnoreCase));
                if (category is null)
                {
                    category = await CategoryRules.NewAsync(db, cancellationToken);
                    (category.Name, category.Image) = (link.Category, "fontawesome::folder");
                    db.Categories.Add(category);
                    await db.SaveChangesAsync(cancellationToken);
                    categories.Add(category);
                    AdminAudit.Add(db, caller, time, "category.create", AdminAudit.Describe("Category", category.Id, category.Name));
                }

                tab.CategoryId = category.CategoryId;
            }

            if (await TabRules.ValidateAsync(db, tab, cancellationToken) is { } invalid)
            {
                return invalid;
            }

            db.Tabs.Add(tab);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, caller, time, "tab.create", AdminAudit.Describe("Tab", tab.Id, tab.Name));
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    // A Homarr config is JSON with an apps list; other JSON and flow-style YAML go on to the YAML reader.
    private static bool TryHomarr(string text, List<DashboardLink> links)
    {
        if (!text.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            if (!json.RootElement.TryGetProperty("apps", out var apps) || apps.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            Homarr(json.RootElement, links);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // - Group:
    //     - Name: { href, icon }
    //     - Subgroup: [ ... ]
    private static void Homepage(YamlSequenceNode items, string group, int depth, List<DashboardLink> links)
    {
        foreach (var (name, value) in items.OfType<YamlMappingNode>().SelectMany(m => m.Children))
        {
            if (value is YamlSequenceNode inner && depth < MaxDepth)
            {
                Homepage(inner, Text(name) ?? group, depth + 1, links);
            }
            else if (value is YamlMappingNode service)
            {
                Add(links, Text(name), Field(service, "href"), group, Field(service, "icon"));
            }
        }
    }

    private static void Dashy(YamlMappingNode root, List<DashboardLink> links)
    {
        foreach (var section in Sequence(root, "sections").OfType<YamlMappingNode>())
        {
            foreach (var item in Sequence(section, "items").OfType<YamlMappingNode>())
            {
                Add(links, Field(item, "title"), Field(item, "url"), Field(section, "name") ?? string.Empty, Field(item, "icon"));
            }
        }
    }

    private static void Homarr(JsonElement root, List<DashboardLink> links)
    {
        var categories = Items(root, "categories")
            .Where(c => Value(c, "id") is not null)
            .ToDictionary(c => Value(c, "id")!, c => Value(c, "name") ?? string.Empty, StringComparer.Ordinal);
        foreach (var app in Items(root, "apps"))
        {
            var external = app.TryGetProperty("behaviour", out var behaviour) ? Value(behaviour, "externalUrl") : null;
            var icon = app.TryGetProperty("appearance", out var appearance) ? Value(appearance, "iconUrl") : null;
            var category = app.TryGetProperty("area", out var area) && area.ValueKind == JsonValueKind.Object &&
                area.TryGetProperty("properties", out var properties) && Value(properties, "id") is { } id
                    ? categories.GetValueOrDefault(id, string.Empty)
                    : string.Empty;
            Add(links, Value(app, "name"), string.IsNullOrWhiteSpace(external) ? Value(app, "url") : external, category, icon);
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    private static string? Value(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? Text(YamlNode node) => (node as YamlScalarNode)?.Value;

    private static string? Field(YamlMappingNode map, string name) =>
        map.Children.TryGetValue(new YamlScalarNode(name), out var value) ? Text(value) : null;

    private static YamlSequenceNode Sequence(YamlMappingNode map, string name) =>
        map.Children.TryGetValue(new YamlScalarNode(name), out var value) && value is YamlSequenceNode sequence ? sequence : new YamlSequenceNode();

    private static void Add(List<DashboardLink> links, string? name, string? url, string category, string? icon)
    {
        // Past the limit only counts, so the whole file is refused rather than cut.
        url = url?.Trim();
        if (links.Count > MaxLinks || string.IsNullOrWhiteSpace(name) || url is null || url.Contains('{', StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps) || !address.HasValidHost())
        {
            return;
        }

        name = Short(name, TabRules.NameLimit);
        links.Add(new DashboardLink(name, url, Short(category, CategoryRules.NameLimit), Image(icon, name)));
    }

    private static string Short(string text, int limit) => text.Trim() is var trimmed && trimmed.Length > limit ? trimmed[..limit].TrimEnd() : trimmed;

    // A picture address is kept; an icon name is used when it's a known app logo, else the link's own name is tried.
    private static string Image(string? icon, string name)
    {
        icon = icon?.Trim();
        if (icon is not null && (icon.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || icon.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            return icon;
        }

        foreach (var candidate in new[] { icon, name })
        {
            var logo = Path.GetFileNameWithoutExtension(candidate ?? string.Empty).ToLowerInvariant().Replace(' ', '-');
            if (logo.StartsWith("hl-", StringComparison.Ordinal))
            {
                logo = logo[3..];
            }

            if (logo.Length > 0 && DashboardIcons.Has(logo))
            {
                return "dashboard-icons::" + logo;
            }
        }

        return "fontawesome::link";
    }
}
