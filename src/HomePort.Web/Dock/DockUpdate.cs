namespace HomePort.Web.Dock;

/// <summary>
/// What changed between a docked tab's manifest snapshot and a newer one ("Check for updates", protocol §11.4). New
/// capabilities need pairing again; new grantable permissions or sandbox tokens need the admin's approval again; the rest
/// can be taken as it is. Tokens HomePort ignores never count.
/// </summary>
internal sealed class DockUpdate(DockManifest old, DockManifest fresh)
{
    public IReadOnlyList<string> NewCapabilities { get; } =
        [.. DockGrants.Known(fresh.Capabilities, DockGrants.Capabilities).Except(old.Capabilities)];

    public IReadOnlyList<string> NewPermissions { get; } =
        [.. DockGrants.Known(fresh.Permissions, DockGrants.Permissions).Except(old.Permissions)];

    public IReadOnlyList<string> NewSandbox { get; } =
        [.. DockGrants.Known(fresh.Sandbox, DockGrants.Sandbox).Except(old.Sandbox)];

    /// <summary>Surfaces HomePort shows that are new, or whose page moved: a moved page needs its own framing proof (§11.4).</summary>
    public IReadOnlyList<string> NewSurfaces { get; } =
    [
        .. DockGrants.Known(fresh.Surfaces.Select(s => s.Name), DockGrants.Surfaces)
            .Where(name => old.Surfaces.FirstOrDefault(s => s.Name == name)?.Path != fresh.Surfaces.First(s => s.Name == name).Path),
    ];

    public bool NewSubjects => fresh.Surfaces.Any(surface =>
        DockGrants.Surfaces.Any(choice => choice.Token == surface.Name) &&
        old.Surfaces.FirstOrDefault(previous => previous.Name == surface.Name) is { } previous && surface.Subjects.Except(previous.Subjects).Any());

    public bool NeedsApproval => NewCapabilities.Count > 0 || NewPermissions.Count > 0 || NewSandbox.Count > 0 || NewSurfaces.Count > 0 || NewSubjects;

    /// <summary>Another app id: not an update of this app at all (protocol 1.1 §11.4), so it's never taken.</summary>
    public bool DifferentApp => old.Id != fresh.Id;

    public bool GatedWithdrawn => !DifferentApp && old.HostGateAllowed && !fresh.HostGateAllowed;

    /// <summary>Every difference, one plain sentence each; empty when the manifest is the same.</summary>
    public IReadOnlyList<string> Changes
    {
        get
        {
            var changes = new List<string>();
            Compare(changes, "App id", old.Id, fresh.Id);
            Compare(changes, "Name", old.Name, fresh.Name);
            Compare(changes, "Version", old.Version, fresh.Version);
            Compare(changes, "Description", old.Description, fresh.Description);
            Compare(changes, "Address it opens", old.EmbedPath, fresh.EmbedPath);
            Compare(changes, "Pairing page", old.PairingPath, fresh.PairingPath);
            Lists(changes, "Capabilities", old.Capabilities, fresh.Capabilities);
            Lists(changes, "Browser features", old.Permissions, fresh.Permissions);
            Lists(changes, "Sandbox", old.Sandbox, fresh.Sandbox);
            Lists(changes, "Sections", old.Sections.Select(Describe), fresh.Sections.Select(Describe));
            if (old.Sections.Select(Describe).Order().SequenceEqual(fresh.Sections.Select(Describe).Order()) &&
                !old.Sections.Select(Describe).SequenceEqual(fresh.Sections.Select(Describe)))
            {
                changes.Add("Sections reordered.");
            }
            Compare(changes, "Search limits", Describe(old.Search), Describe(fresh.Search));
            Lists(changes, "Surfaces", old.Surfaces.Select(Describe), fresh.Surfaces.Select(Describe));
            if (NewSubjects)
            {
                changes.Add("A surface now asks to take new subject kinds.");
            }
            Compare(changes, "Account status", old.StatusPath, fresh.StatusPath);
            Compare(changes, "Badges", old.BadgesPath, fresh.BadgesPath);
            Compare(changes, "Page for a person", old.Manage.User, fresh.Manage.User);
            Compare(changes, "Page for a group", old.Manage.Group, fresh.Manage.Group);
            Compare(changes, "Page for a new person", old.Manage.NewUser, fresh.Manage.NewUser);
            Compare(changes, "Page for a new group", old.Manage.NewGroup, fresh.Manage.NewGroup);
            Compare(changes, "Page for connecting an app", old.Manage.ConnectApp, fresh.Manage.ConnectApp);
            if (old.HostGateAllowed != fresh.HostGateAllowed)
            {
                changes.Add(fresh.HostGateAllowed ? "The app now allows gated docking." : "The app no longer allows gated docking.");
            }
            Compare(changes, "Automation (MCP)", old.Agent?.Mcp, fresh.Agent?.Mcp);
            Compare(changes, "Automation (OpenAPI)", old.Agent?.OpenApi, fresh.Agent?.OpenApi);
            if (old.SameSiteRequired != fresh.SameSiteRequired)
            {
                changes.Add(fresh.SameSiteRequired ? "It now needs to be on the same site as HomePort." : "It no longer needs to be on the same site as HomePort.");
            }

            if (changes.Count == 0 && old.Json != fresh.Json)
            {
                changes.Add("Small changes that don't affect HomePort (icons, links or details).");
            }

            return changes;
        }
    }

    /// <summary>
    /// What the app offers that the tab isn't allowed, by name. An approval can be older than HomePort's own support for
    /// something, and then nothing in the manifest changes to say so.
    /// </summary>
    public static IReadOnlyList<string> NotAllowed(DockApp dock, DockManifest manifest, bool status)
    {
        var capabilities = DockRules.Tokens(dock.Grants);
        var surfaces = DockRules.Tokens(dock.Surfaces);
        return
        [
            .. DockGrants.Capabilities.Where(c => c.Token != "surfaces" && (c.Token != "status" || status) && manifest.Capabilities.Contains(c.Token) && !capabilities.Contains(c.Token)).Select(c => c.Label),
            .. DockGrants.Surfaces.Where(c => manifest.Capabilities.Contains("surfaces") && manifest.Surfaces.Any(s => s.Name == c.Token) && !surfaces.Contains(c.Token)).Select(c => c.Label),
        ];
    }

    private static void Compare(List<string> changes, string what, string? before, string? after)
    {
        if (before != after)
        {
            changes.Add($"{what}: {before ?? "none"} → {after ?? "none"}");
        }
    }

    private static void Lists(List<string> changes, string what, IEnumerable<string> before, IEnumerable<string> after)
    {
        var was = before.ToList();
        var now = after.ToList();
        var added = now.Except(was).ToList();
        var removed = was.Except(now).ToList();
        if (added.Count > 0)
        {
            changes.Add($"{what} added: {string.Join(", ", added)}");
        }

        if (removed.Count > 0)
        {
            changes.Add($"{what} removed: {string.Join(", ", removed)}");
        }
    }

    private static string Describe(DockSection section) =>
        $"{section.Label} ({section.Id}) at {section.Path}{(section.Requires is { } requires ? $", for {requires}" : null)}{(section.Icon is { } icon ? $", icon {icon}" : null)}";

    private static string Describe(DockSurface surface) => $"{surface.Name} at {surface.Path}, at least {DockRules.Number(surface.MinHeight)} px high" +
        (surface.Subjects.Count > 0 ? $", subjects {string.Join(", ", surface.Subjects)}" : null);

    private static string Describe(DockSearch search) =>
        $"{DockRules.Number(search.MaxResults)} results, {DockRules.Number(search.TimeoutMs)} ms, from {DockRules.Number(search.MinQueryLength)} characters";
}
