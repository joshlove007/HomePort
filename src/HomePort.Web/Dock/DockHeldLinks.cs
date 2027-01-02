namespace HomePort.Web.Dock;

/// <summary>
/// Manage links that wait for a card (protocol 1.8.1 §11.5): one that's new in an update of a docked app, and belongs to a
/// card an Admin hasn't allowed, stays hidden until that card is allowed. <see cref="DockApp.HeldLinks"/> has the cards
/// whose link waits. It's worked out with every manifest HomePort takes, and nothing else changes it, so a link that
/// already showed never goes because of a card.
/// </summary>
internal static class DockHeldLinks
{
    // Only the pairs the protocol names. The other links belong to no card.
    private static readonly (string Surface, Func<DockManage, string?> Link)[] Pairs =
    [
        ("admin.user", links => links.User),
        ("admin.group", links => links.Group),
    ];

    /// <summary>
    /// What waits once <paramref name="docked"/>, with what's allowed now, has <paramref name="fresh"/>.
    /// <paramref name="before"/> is the same app as it was docked until now, or null when it wasn't: then there's no update,
    /// and the Admin sees all of it at once.
    /// </summary>
    public static string After(DockApp? before, DockApp docked, DockManifest fresh)
    {
        if (before is null)
        {
            return string.Empty;
        }

        var old = DockManifest.FromSnapshot(before.Manifest, before.Origin);
        if (old?.Id != fresh.Id)
        {
            return string.Empty;
        }

        var waited = DockRules.Tokens(before.HeldLinks);
        return DockRules.Join(Pairs.Where(pair => pair.Link(fresh.Manage) is not null && !Allowed(docked, pair.Surface) &&
            (pair.Link(old.Manage) is null
                ? fresh.Surfaces.Any(surface => surface.Name == pair.Surface)
                // It had this link already, maybe at another address: it goes on as it was, shown or waiting.
                : waited.Contains(pair.Surface))).Select(pair => pair.Surface));
    }

    /// <summary>The links of <paramref name="manifest"/>, the one <paramref name="docked"/> has, that may show.</summary>
    public static DockManage Shown(DockApp docked, DockManifest manifest)
    {
        var waiting = DockRules.Tokens(docked.HeldLinks);
        return manifest.Manage with
        {
            User = waiting.Contains("admin.user") ? null : manifest.Manage.User,
            Group = waiting.Contains("admin.group") ? null : manifest.Manage.Group,
        };
    }

    private static bool Allowed(DockApp docked, string surface) =>
        DockRules.Tokens(docked.Grants).Contains("surfaces") && DockRules.Tokens(docked.Surfaces).Contains(surface);
}
