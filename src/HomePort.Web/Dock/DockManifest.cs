using System.Text.Json;

namespace HomePort.Web.Dock;

public sealed record DockIcon(string Src, string? Sizes, string Type);

/// <summary>A section of the app. <paramref name="Icon"/> (protocol 1.3 §11.2) is a path to a public SVG or PNG on the app's origin.</summary>
public sealed record DockSection(string Id, string Label, string Path, string? Requires, string? Icon = null);

public sealed record DockLink(string Rel, string Path, string? Label);

/// <summary>A small page of the app a host can show inside its own pages (protocol 1.1 §8.3).</summary>
public sealed record DockSurface(string Name, string Path, int MinHeight, IReadOnlyList<string> Subjects)
{
    /// <summary>The subject kind this surface takes whether it lists it or not (protocol §8.3), and that no other surface takes.</summary>
    internal static string? OwnSubject(string name) => name switch
    {
        "admin.user" => "user",
        "admin.group" => "group",
        _ => null,
    };
}

/// <summary>
/// The app's own pages for managing people and groups, and for connecting another app to it (protocol 1.4 §11.5), as
/// templates: <c>{id}</c> stands for an objectGUID. Links only: the app decides what somebody may do there.
/// </summary>
public sealed record DockManage(string? User = null, string? Group = null, string? NewUser = null, string? NewGroup = null, string? ConnectApp = null)
{
    internal const string Id = "{id}";

    /// <summary>The template with <paramref name="id"/> in it, then checked (§9) against <paramref name="origin"/>; null when there's none.</summary>
    internal static string? Path(string? template, Guid id, string origin) =>
        id == Guid.Empty ? null : DockRules.Path(template?.Replace(Id, id.ToString("D"), StringComparison.Ordinal), origin);
}

/// <summary>Where the app describes itself to automation (protocol 1.1 §11.2): discovery only, never used by HomePort.</summary>
public sealed record DockAgent(string? Mcp, string? OpenApi);

public sealed record DockSearch(int MaxResults, int TimeoutMs, int MinQueryLength)
{
    public static DockSearch Default { get; } = new(10, 1000, 2);
}

/// <summary>
/// An app's Dock manifest (<c>/.well-known/dock-app.json</c>, protocol §11), checked against
/// the Dock spec's <c>dock-app.schema.json</c> and the protocol's own rules: every path (§9) against the app's origin, text
/// cleaned (§6). Unknown fields are ignored; anything else wrong is an error and the manifest isn't used.
/// </summary>
public sealed class DockManifest
{
    public const int MaxBytes = 64 * 1024;

    public required string Origin { get; init; }

    /// <summary>The app's base address the manifest was found under (<c>https://apps.example/ship/</c>), when it was fetched.</summary>
    public string? Base { get; init; }

    /// <summary>The manifest exactly as fetched, kept as the snapshot.</summary>
    public required string Json { get; init; }

    public required IReadOnlyList<int> SupportedVersions { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Version { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<DockIcon> Icons { get; init; } = [];

    /// <summary>What the tab loads, checked (§9): a path on <see cref="Origin"/>.</summary>
    public string EmbedPath { get; init; } = "/";

    public bool SameSiteRequired { get; init; }

    public bool HostGateAllowed { get; init; }

    public IReadOnlyList<string> Permissions { get; init; } = [];

    public IReadOnlyList<string> Sandbox { get; init; } = [];

    public required IReadOnlyList<string> Capabilities { get; init; }

    public IReadOnlyList<DockSection> Sections { get; init; } = [];

    public IReadOnlyList<DockLink> Links { get; init; } = [];

    public DockSearch Search { get; init; } = DockSearch.Default;

    public string? PairingPath { get; init; }

    public string? Homepage { get; init; }

    public IReadOnlyList<DockSurface> Surfaces { get; init; } = [];

    /// <summary>Where a host's browser reads account status (protocol 1.1 §8.4); no query or fragment.</summary>
    public string? StatusPath { get; init; }

    public string? BadgesPath { get; init; }

    public DockAgent? Agent { get; init; }

    /// <summary>The app's pages for people and groups; an entry that breaks the rules is left out (protocol 1.4 §11.5).</summary>
    public DockManage Manage { get; init; } = new();

    /// <summary>
    /// The app is a SHIP that can be connected in one go (the suite's C29 §2): <c>"ownwatersConnectVersions"</c> is an array with the
    /// number 1. Any other value is as if it wasn't there. It only decides whether that is offered.
    /// </summary>
    public bool Connects { get; init; }

    public string EmbedUrl => Origin + EmbedPath;

    /// <summary>Parses and checks <paramref name="json"/> for the app on <paramref name="origin"/>; null with the problems when it fails.</summary>
    public static DockManifest? Parse(string json, string origin, out IReadOnlyList<string> errors, string? baseAddress = null) =>
        Parse(json, origin, out errors, baseAddress, stored: false);

    private static DockManifest? Parse(string json, string origin, out IReadOnlyList<string> errors, string? baseAddress, bool stored)
    {
        var problems = new List<string>();
        errors = problems;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
            var reader = new Reader(origin, problems, stored);
            var manifest = reader.Manifest(document.RootElement, json, baseAddress);
            return problems.Count == 0 ? manifest : null;
        }
        catch (JsonException)
        {
            problems.Add("It isn't valid JSON (comments, trailing commas and repeated names aren't allowed).");
            return null;
        }
        catch (InvalidOperationException)
        {
            // GetString on text JSON allows but .NET can't decode, such as a lone surrogate (\uD800).
            problems.Add("It has text that isn't valid Unicode.");
            return null;
        }
    }

    /// <summary>
    /// A snapshot HomePort stored itself: parsed the same way, null if it somehow no longer passes. An app docked before
    /// 1.4 may have had a <c>manage</c> of its own, which was ignored then, so here a wrong one still is.
    /// </summary>
    public static DockManifest? FromSnapshot(string json, string origin) => Parse(json, origin, out _, null, stored: true);

    /// <summary>Walks the JSON, collecting every problem with where it is.</summary>
    private sealed class Reader(string origin, List<string> problems, bool stored)
    {
        public DockManifest? Manifest(JsonElement root, string json, string? baseAddress)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                problems.Add("It must be a JSON object.");
                return null;
            }

            if (!root.TryGetProperty("manifestVersion", out var format) || format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var number) || number != 1)
            {
                problems.Add("manifestVersion must be 1.");
            }

            var versions = Array(root, "supportedVersions", 1, 8, required: true, unique: true, (item, at) =>
                item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var version) && version >= 1 ? version : Fail<int>(at, "must be a whole number of at least 1"));
            var id = Token(root, "id", required: true);
            var name = Label(root, "name", 40, required: true);
            var version = String(root, "version", 1, 32, value => value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-'), "may only use letters, digits, '.', '+' and '-'");
            var description = String(root, "description", 0, 200) is { } text ? DockRules.Text(text, 200) : null;
            var icons = Array(root, "icons", 1, 4, required: false, unique: false, Icon);
            var capabilities = Array(root, "capabilities", 0, 16, required: true, unique: true, TokenItem);

            var embedPath = "/";
            var sameSite = false;
            var hostGate = false;
            List<string> permissions = [];
            List<string> sandbox = [];
            if (Object(root, "embed") is { } embed)
            {
                embedPath = Path(embed, "embed.url") ?? "/";
                if (embed.TryGetProperty("sameSiteRequired", out var flag))
                {
                    sameSite = flag.ValueKind == JsonValueKind.True || (flag.ValueKind != JsonValueKind.False && Fail<bool>("embed.sameSiteRequired", "must be true or false"));
                }

                if (embed.TryGetProperty("hostGate", out var gate))
                {
                    hostGate = gate.ValueKind == JsonValueKind.String && gate.GetString() == "allowed";
                }

                permissions = Array(embed, "permissions", 0, 16, required: false, unique: true, TokenItem, "embed.");
                sandbox = Array(embed, "sandbox", 0, 8, required: false, unique: true, TokenItem, "embed.");
            }

            var sections = Array(root, "sections", 0, 8, required: false, unique: false, (item, at) =>
                item.ValueKind != JsonValueKind.Object ? Fail<DockSection>(at, "must be an object")
                : new DockSection(Token(item, "id", true, at) ?? string.Empty, Label(item, "label", 40, true, at) ?? string.Empty,
                    Path(item, $"{at}.path", required: true) ?? "/", Token(item, "requires", false, at), SectionIcon(item)));
            var links = Array(root, "links", 0, 8, required: false, unique: false, (item, at) =>
                item.ValueKind != JsonValueKind.Object ? Fail<DockLink>(at, "must be an object")
                : new DockLink(Token(item, "rel", true, at) ?? string.Empty, Path(item, $"{at}.path", required: true) ?? "/", Label(item, "label", 40, false, at)));

            var search = DockSearch.Default;
            if (Object(root, "search") is { } limits)
            {
                search = new DockSearch(Integer(limits, "search.maxResults", 1, 20) ?? 10, Integer(limits, "search.timeoutMs", 100, 1500) ?? 1000,
                    Integer(limits, "search.minQueryLength", 1, 10) ?? 2);
            }

            string? pairing = null;
            if (Object(root, "pairing") is { } pair)
            {
                pairing = Path(pair, "pairing.url", required: true);
            }

            if (Object(root, "oidc") is { } oidc)
            {
                HttpsUrl(oidc, "oidc.issuer");
                Path(oidc, "oidc.redirectPath");
            }

            var surfaces = Surfaces(root);
            string? status = null;
            if (Object(root, "status") is { } statusRead)
            {
                status = statusRead.TryGetProperty("path", out var raw) && raw.ValueKind == JsonValueKind.String && raw.GetString()!.IndexOfAny(['?', '#']) >= 0
                    ? Fail<string>("status.path", "must not have a query or fragment")
                    : Path(statusRead, "status.path", required: true);
            }

            string? badges = null;
            if (Object(root, "badges") is { } badgeRead)
            {
                badges = badgeRead.TryGetProperty("path", out var raw) && raw.ValueKind == JsonValueKind.String && raw.GetString()!.IndexOfAny(['?', '#']) >= 0
                    ? Fail<string>("badges.path", "must not have a query or fragment")
                    : Path(badgeRead, "badges.path", required: true);
            }

            DockAgent? agent = null;
            if (Object(root, "agent") is { } automation)
            {
                agent = new DockAgent(Path(automation, "agent.mcp"), Path(automation, "agent.openapi"));
            }

            return new DockManifest
            {
                Origin = origin,
                Base = baseAddress,
                Json = json,
                SupportedVersions = versions,
                Id = id ?? string.Empty,
                Name = name ?? string.Empty,
                Version = version,
                Description = description,
                Icons = icons,
                EmbedPath = embedPath,
                SameSiteRequired = sameSite,
                HostGateAllowed = hostGate,
                Permissions = permissions,
                Sandbox = sandbox,
                Capabilities = capabilities,
                Sections = sections,
                Links = links,
                Search = search,
                PairingPath = pairing,
                Homepage = HttpsUrl(root, "homepage"),
                Surfaces = surfaces,
                StatusPath = status,
                BadgesPath = badges,
                Agent = agent is { Mcp: null, OpenApi: null } ? null : agent,
                Manage = Manage(root),
                Connects = root.TryGetProperty("ownwatersConnectVersions", out var connects) && connects.ValueKind == JsonValueKind.Array &&
                           connects.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version == 1),
            };
        }

        /// <summary><c>surfaces</c>: at most 8, by token name, each with a path and an optional <c>minHeight</c> (default 80).</summary>
        private List<DockSurface> Surfaces(JsonElement root)
        {
            if (Object(root, "surfaces") is not { } surfaces)
            {
                return [];
            }

            var entries = surfaces.EnumerateObject().ToList();
            if (entries.Count > 8)
            {
                problems.Add("surfaces may have at most 8 entries.");
                return [];
            }

            var list = new List<DockSurface>();
            foreach (var entry in entries)
            {
                var at = $"surfaces.{entry.Name}";
                if (!DockRules.IsToken(entry.Name))
                {
                    Fail<string>($"surfaces[{DockRules.Number(list.Count)}]", "must be named with a lowercase token");
                    continue;
                }

                if (entry.Value.ValueKind != JsonValueKind.Object)
                {
                    Fail<string>(at, "must be an object");
                    continue;
                }

                var subjects = Array(entry.Value, "subjects", 1, 4, false, true, (item, position) =>
                    item.ValueKind == JsonValueKind.String ? item.GetString()! : Fail<string>(position, "must be text"), at + ".");
                if (subjects.Any(s => !DockRules.IsToken(s)))
                {
                    problems.Add($"{at}.subjects must list lowercase tokens.");
                }
                // "group" anywhere else is ignored like a kind HomePort doesn't know, as it was before 1.4.
                subjects = subjects.Where(s => s is "user" or "container" or "project" or "hostname").ToList();
                if (subjects.Contains("user") && entry.Name != "admin.user" || entry.Name.StartsWith("account.", StringComparison.Ordinal) && subjects.Count > 0)
                {
                    problems.Add($"{at}.subjects may only list user for admin.user; account surfaces take none.");
                }
                if (entry.Name.StartsWith("account.", StringComparison.Ordinal) && entry.Name is not ("account.profile" or "account.security") ||
                    entry.Name.StartsWith("admin.", StringComparison.Ordinal) && DockSurface.OwnSubject(entry.Name) is null)
                {
                    continue;
                }

                if (DockSurface.OwnSubject(entry.Name) is { } own && !subjects.Contains(own))
                {
                    subjects.Add(own);
                }

                list.Add(new DockSurface(entry.Name, Path(entry.Value, $"{at}.path", required: true) ?? "/", Integer(entry.Value, $"{at}.minHeight", 0, 2000) ?? 80, subjects));
            }

            return list;
        }

        // A bad entry never refuses the manifest: it's as if it weren't there. A manage that isn't an object, or has too
        // many entries, does (§11.4).
        private DockManage Manage(JsonElement root)
        {
            if (!root.TryGetProperty("manage", out var manage))
            {
                return new DockManage();
            }

            if (manage.ValueKind != JsonValueKind.Object || manage.EnumerateObject().Count() > 8)
            {
                if (!stored)
                {
                    problems.Add("manage must be an object with at most 8 entries.");
                }

                return new DockManage();
            }

            string? Link(string name, bool takesId) =>
                manage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= DockRules.PathLimit } text &&
                !text.Contains('#', StringComparison.Ordinal) && text.Split(DockManage.Id).Length == (takesId ? 2 : 1) &&
                DockRules.Path(text.Replace(DockManage.Id, "00000000-0000-0000-0000-000000000001", StringComparison.Ordinal), origin) is not null ? text : null;

            return new DockManage(Link("user", true), Link("group", true), Link("users/new", false), Link("groups/new", false), Link("apps/connect", false));
        }

        private DockIcon Icon(JsonElement item, string at)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return Fail<DockIcon>(at, "must be an object");
            }

            var src = Path(item, $"{at}.src", required: true) ?? "/";
            var sizes = String(item, "sizes", 1, 9, value => value == "any" || SizePattern(value), "must be \"any\" or like \"192x192\"", at);
            var type = String(item, "type", 1, 20, value => value is "image/svg+xml" or "image/png", "must be image/svg+xml or image/png", at, required: true);
            return new DockIcon(src, sizes, type ?? string.Empty);
        }

        private static bool SizePattern(string value) =>
            value.Split('x') is [var width, var height] && Dimension(width) && Dimension(height);

        private static bool Dimension(string value) => value.Length is >= 1 and <= 4 && value[0] != '0' && value.All(char.IsAsciiDigit);

        private string TokenItem(JsonElement item, string at) =>
            item.ValueKind == JsonValueKind.String && DockRules.IsToken(item.GetString()) ? item.GetString()! : Fail<string>(at, "must be a lowercase token");

        private List<T> Array<T>(JsonElement parent, string name, int min, int max, bool required, bool unique, Func<JsonElement, string, T> item, string prefix = "")
        {
            var at = prefix + name;
            if (!parent.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    problems.Add($"{at} is missing.");
                }

                return [];
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                return Fail<List<T>>(at, "must be a list") ?? [];
            }

            var count = value.GetArrayLength();
            if (count < min || count > max)
            {
                problems.Add(min == 0 ? $"{at} may have at most {max} entries." : $"{at} must have {min} to {max} entries.");
                return [];
            }

            var items = value.EnumerateArray().Select((element, index) => item(element, $"{at}[{DockRules.Number(index)}]")).ToList();
            if (unique && items.Distinct().Count() != items.Count)
            {
                problems.Add($"{at} lists something twice.");
            }

            return items;
        }

        private JsonElement? Object(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out var value))
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Object)
            {
                return value;
            }

            problems.Add($"{name} must be an object.");
            return null;
        }

        private string? String(JsonElement parent, string name, int min, int max, Func<string, bool>? valid = null, string? rule = null, string? at = null, bool required = false)
        {
            var where = at is null ? name : $"{at}.{name}";
            if (!parent.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    problems.Add($"{where} is missing.");
                }

                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                return Fail<string>(where, "must be text");
            }

            var text = value.GetString()!;
            var length = DockRules.Length(text);
            if (length < min || length > max)
            {
                return Fail<string>(where, min == 0 ? $"may be at most {max} characters" : $"must be {min} to {max} characters");
            }

            return valid is null || valid(text) ? text : Fail<string>(where, rule!);
        }

        private string? Token(JsonElement parent, string name, bool required = false, string? at = null)
        {
            var text = String(parent, name, 1, 64, DockRules.IsToken, "must be a lowercase token (letters, digits, '.', '_' and '-')", at, required);
            return text;
        }

        /// <summary>A label: 1 to <paramref name="limit"/> characters with something left after the text rules.</summary>
        private string? Label(JsonElement parent, string name, int limit, bool required = false, string? at = null)
        {
            if (String(parent, name, 1, limit, at: at, required: required) is not { } raw)
            {
                return null;
            }

            return DockRules.Text(raw, limit) ?? Fail<string>(at is null ? name : $"{at}.{name}", "has no visible text");
        }

        private string? Path(JsonElement parent, string at, bool required = false)
        {
            var name = at[(at.LastIndexOf('.') + 1)..];
            if (!parent.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    problems.Add($"{at} is missing.");
                }

                return null;
            }

            return value.ValueKind == JsonValueKind.String && DockRules.Path(value.GetString(), origin) is { } path
                ? path
                : Fail<string>(at, "must be a path on the app's own address, starting with a single /");
        }

        // An icon that breaks the rules is left out and the section stays (H19), so it's never a problem with the manifest.
        private string? SectionIcon(JsonElement section) =>
            section.TryGetProperty("icon", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 2048 } icon &&
            icon.IndexOfAny(['?', '#']) < 0 ? DockRules.Path(icon, origin) : null;

        private int? Integer(JsonElement parent, string at, int min, int max)
        {
            var name = at[(at.LastIndexOf('.') + 1)..];
            if (!parent.TryGetProperty(name, out var value))
            {
                return null;
            }

            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max
                ? number
                : Fail<int?>(at, $"must be a whole number from {min} to {max}");
        }

        private string? HttpsUrl(JsonElement parent, string at)
        {
            var name = at[(at.LastIndexOf('.') + 1)..];
            if (!parent.TryGetProperty(name, out var value))
            {
                return null;
            }

            return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 500 } text &&
                   text.StartsWith("https://", StringComparison.Ordinal) && Uri.TryCreate(text, UriKind.Absolute, out _)
                ? text
                : Fail<string>(at, "must be an https:// address");
        }

        private T Fail<T>(string at, string rule)
        {
            problems.Add($"{at} {rule}.");
            return default!;
        }
    }
}
