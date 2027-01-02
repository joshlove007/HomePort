using HomePort.Web.Dock;

namespace HomePort.Tests.Dock;

/// <summary>Which manage links wait for a card (protocol 1.8.1 §11.5), update after update. <see cref="DockPairingTests"/> has the saves.</summary>
public sealed class DockHeldLinksTests
{
    private const string UserLink = "\"user\":\"/people/{id}\"";
    private const string GroupLink = "\"group\":\"/groups/{id}\"";
    private const string UserCard = "\"admin.user\":{\"path\":\"/card/user\"}";
    private const string GroupCard = "\"admin.group\":{\"path\":\"/card/group\"}";

    private DockApp? _dock;

    [Fact]
    public void A_new_link_waits_for_the_card_it_came_with_until_thats_allowed()
    {
        Take(links: UserLink, cards: UserCard, allowed: "admin.user");
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "admin.user");
        Assert.Equal(("/people/{id}", null), Shown());

        // Newer manifests, another address and approving something else don't bring it out.
        Take(links: $"{UserLink},\"group\":\"/elsewhere/{{id}}\"", cards: $"{UserCard},{GroupCard}", allowed: "admin.user");
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "account.profile");
        Assert.Equal(("/people/{id}", null), Shown());

        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "admin.group");
        Assert.Equal(("/people/{id}", "/groups/{id}"), Shown());

        // Not allowed any more later: it has shown, so it stays.
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "");
        Assert.Equal(("/people/{id}", "/groups/{id}"), Shown());
    }

    [Fact]
    public void Each_link_waits_for_its_own_card_only()
    {
        Take(links: "", cards: "", allowed: "");
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "admin.group");
        Assert.Equal((null, "/groups/{id}"), Shown());
    }

    [Theory]
    [InlineData("/groups/{id}")]
    [InlineData("/moved/{id}")]
    public void A_link_that_showed_never_goes_because_of_a_new_card(string path)
    {
        Take(links: GroupLink, cards: "", allowed: "");
        Take(links: $"\"group\":\"{path}\"", cards: GroupCard, allowed: "");
        Assert.Equal((null, path), Shown());
    }

    /// <summary>An app that goes back after a bad update, and forward again. <paramref name="card"/>: what the older version still offers.</summary>
    [Theory]
    [InlineData("", "", true)]
    [InlineData("", GroupCard, true)]
    [InlineData("admin.group", "", true)]
    [InlineData("", "", false)]
    [InlineData("", GroupCard, false)]
    public void A_link_that_showed_is_still_there_after_a_version_without_it(string allowed, string card, bool noted)
    {
        Take(links: GroupLink, cards: GroupCard, allowed);
        if (!noted)
        {
            // Docked before HomePort kept which links have shown.
            _dock!.ShownLinks = "";
        }

        Take(links: "", cards: card, allowed: "");
        Take(links: "", cards: card, allowed: "");
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "");

        // The other link has never shown, so that one does wait.
        Assert.Equal((null, "/groups/{id}"), Shown());
    }

    [Fact]
    public void A_link_that_never_showed_still_waits_after_a_version_without_it()
    {
        Take(links: "", cards: "", allowed: "");
        Take(links: GroupLink, cards: GroupCard, allowed: "");
        Take(links: "", cards: GroupCard, allowed: "");
        Take(links: GroupLink, cards: GroupCard, allowed: "");
        Assert.Equal((null, null), Shown());
    }

    [Fact]
    public void Another_app_in_the_tab_starts_over()
    {
        Take(links: GroupLink, cards: GroupCard, allowed: "");
        _dock!.Manifest = _dock.Manifest.Replace("test.fake.ship", "test.fake.other", StringComparison.Ordinal);
        Take(links: UserLink, cards: UserCard, allowed: "");
        Assert.Equal("admin.user", _dock.ShownLinks);
    }

    [Fact]
    public void An_app_docked_before_this_was_kept_goes_on_showing_what_it_shows()
    {
        // As it was saved: the card offered and not allowed, the link there, and no note about it.
        var manifest = Manifest($"{UserLink},{GroupLink}", $"{UserCard},{GroupCard}");
        _dock = new DockApp { Origin = FakeDockApp.Origin, Manifest = manifest.Json, Grants = "surfaces", Surfaces = "admin.user" };
        Assert.Equal(("/people/{id}", "/groups/{id}"), Shown());

        Take(links: $"{UserLink},\"group\":\"/moved/{{id}}\"", cards: $"{UserCard},{GroupCard}", allowed: "admin.user");
        Assert.Equal(("/people/{id}", "/moved/{id}"), Shown());
    }

    [Fact]
    public void A_link_that_belongs_to_no_card_never_waits_for_one()
    {
        const string others = "\"users/new\":\"/new/user\",\"groups/new\":\"/new/group\",\"apps/connect\":\"/connect\"";
        Take(links: "", cards: "", allowed: "");
        // The app has no group card, so there's nothing for its group link to wait for either.
        Take(links: $"{others},{UserLink},{GroupLink}", cards: UserCard, allowed: "");

        Assert.Equal(new DockManage(null, "/groups/{id}", "/new/user", "/new/group", "/connect"), DockHeldLinks.Shown(_dock!, DockManifest.FromSnapshot(_dock!.Manifest, _dock.Origin)!));
    }

    [Fact]
    public void A_waiting_link_shows_once_its_card_isnt_offered_any_more_and_stays()
    {
        Take(links: "", cards: "", allowed: "");
        Take(links: GroupLink, cards: GroupCard, allowed: "");
        Assert.Equal((null, null), Shown());

        // Nothing is left to allow, so waiting would never end.
        Take(links: GroupLink, cards: "", allowed: "");
        Assert.Equal((null, "/groups/{id}"), Shown());

        Take(links: GroupLink, cards: GroupCard, allowed: "");
        Assert.Equal((null, "/groups/{id}"), Shown());
    }

    [Fact]
    public void Docking_it_the_first_time_is_no_update()
    {
        Take(links: $"{UserLink},{GroupLink}", cards: $"{UserCard},{GroupCard}", allowed: "admin.user");
        Assert.Equal(("/people/{id}", "/groups/{id}"), Shown());
    }

    private static DockManifest Manifest(string links, string cards) =>
        DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"pairing\"", $$"""
            "surfaces":{{{cards}}},"manage":{{{links}}},"pairing"
            """, StringComparison.Ordinal), FakeDockApp.Origin, out var errors) ?? throw new InvalidOperationException(string.Join(" ", errors));

    private void Take(string links, string cards, string allowed)
    {
        var fresh = Manifest(links, cards);
        var docked = new DockApp { Origin = FakeDockApp.Origin, Manifest = fresh.Json, Grants = allowed.Length == 0 ? "theme" : "theme surfaces", Surfaces = allowed };
        DockHeldLinks.Note(_dock, docked, fresh);
        _dock = docked;
    }

    private (string? User, string? Group) Shown()
    {
        var shown = DockHeldLinks.Shown(_dock!, DockManifest.FromSnapshot(_dock!.Manifest, _dock.Origin)!);
        return (shown.User, shown.Group);
    }
}
