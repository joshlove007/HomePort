namespace HomePort.Web.Dock;

/// <summary>
/// Manage links that wait for a card (protocol 1.8.1 §11.5): a link that arrives in the same update as its card waits until
/// an Admin allows the card or the app no longer offers it. Every other link shows at once. <see cref="DockApp.HeldLinks"/>
/// has the cards whose link waits, <see cref="DockApp.ShownLinks"/> those whose link has ever shown: that one never waits
/// again, also when the app takes both out for a version. Both are worked out with every manifest HomePort takes, against
/// the one it had, and nothing else changes them.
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
    /// Notes in <paramref name="docked"/>, with what's allowed now, what waits and what has shown once it has
    /// <paramref name="fresh"/>. <paramref name="before"/> is the same app as it was docked until now, or null when it
    /// wasn't: then there's no update, and the Admin sees all of it at once.
    /// </summary>
    public static void Note(DockApp? before, DockApp docked, DockManifest fresh)
    {
        var old = before is null ? null : DockManifest.FromSnapshot(before.Manifest, before.Origin);
        var last = old?.Id == fresh.Id ? before : null;
        var (held, shown) = (new List<string>(), new List<string>());
        foreach (var (surface, link) in Pairs)
        {
            var waited = last is not null && DockRules.Tokens(last.HeldLinks).Contains(surface);
            // What the last manifest had without waiting has shown too: for apps docked before this, nothing else is known.
            var showed = last is not null && (DockRules.Tokens(last.ShownLinks).Contains(surface) || (link(old!.Manage) is not null && !waited));
            var has = link(fresh.Manage) is not null;
            var cameWithItsCard = last is not null && !showed && DockGrants.NewSurfaces(old, fresh).Contains(surface);
            if (has && (waited || cameWithItsCard) && !Allowed(docked, surface) && DockGrants.OfferedSurfaces(fresh).Any(card => card.Token == surface))
            {
                held.Add(surface);
            }
            else if (has || showed)
            {
                shown.Add(surface);
            }
        }

        (docked.HeldLinks, docked.ShownLinks) = (DockRules.Join(held), DockRules.Join(shown));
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

    /// <summary>Said after an approval in which the app refused to show <paramref name="refused"/> cards here, when a link waits with one. Else null.</summary>
    public static string? WaitingToo(string heldLinks, IReadOnlyCollection<string> refused)
    {
        var held = DockRules.Tokens(heldLinks);
        var pages = new[] { ("admin.user", "a person's page"), ("admin.group", "a group's page") }
            .Where(page => held.Contains(page.Item1) && refused.Contains(page.Item1)).Select(page => page.Item2).ToList();
        return pages.Count switch
        {
            0 => null,
            1 => $" The new link to {pages[0]} waits with its card.",
            _ => $" The new links to {string.Join(" and ", pages)} wait with their cards.",
        };
    }

    private static bool Allowed(DockApp docked, string surface) =>
        DockRules.Tokens(docked.Grants).Contains("surfaces") && DockRules.Tokens(docked.Surfaces).Contains(surface);
}
