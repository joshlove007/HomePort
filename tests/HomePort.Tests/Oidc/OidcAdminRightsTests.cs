using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Tests.Oidc;

/// <summary>When the single sign-on pages ask "Give admin rights?" before saving, and what they say.</summary>
public sealed class OidcAdminRightsTests
{
    private const string Generic = "generic";

    private static readonly List<Group> Groups =
    [
        new() { Id = GroupLevels.Admin, Name = "Admin" }, new() { Id = GroupLevels.CoAdmin, Name = "Co-Admin" }, new() { Id = GroupLevels.User, Name = "User", IsDefault = true },
    ];

    private static Dictionary<string, int> Owners => new() { ["Owners"] = GroupLevels.Admin };

    /// <summary>Single sign-on on, one provider on, no mappings; changed by <paramref name="edit"/>.</summary>
    private static OidcConfig Config(Action<OidcSettings, OidcProviderSettings>? edit = null)
    {
        var (shared, provider) = (new OidcSettings { Enabled = true }, new OidcProviderSettings { Enabled = true, DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" });
        edit?.Invoke(shared, provider);
        return new OidcConfig(shared, new Dictionary<string, OidcProviderSettings> { [Generic] = provider });
    }

    private static string? Ask(OidcConfig before, OidcConfig after) => OidcAdminRights.Question(before, after, Groups);

    [Fact]
    public void It_names_every_group_that_gets_admin_rights()
    {
        var question = Ask(Config(), Config((shared, _) =>
        {
            shared.UpdateGroupsOnLogin = true;
            shared.DefaultGroupId = GroupLevels.CoAdmin;
            shared.GroupMappings = new() { ["Staff"] = GroupLevels.Admin, ["Owners"] = GroupLevels.Admin, ["Friends"] = GroupLevels.User };
        }));

        Assert.StartsWith(
            "With these settings, everyone in \"Owners\" or \"Staff\" becomes an Admin at their next single sign-on and a new account for anyone no mapping matches starts as a Co-Admin. Admins control",
            question, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_new_accounts_are_named_while_existing_ones_keep_their_group() =>
        Assert.StartsWith(
            "With these settings, a new account for anyone in \"Owners\" starts as an Admin. People who already have an account keep their group.",
            Ask(Config(), Config((shared, _) => shared.GroupMappings = Owners)), StringComparison.Ordinal);

    [Fact]
    public void Turning_single_sign_on_on_asks_about_what_a_provider_was_set_up_with()
    {
        var off = Config((shared, provider) => (shared.Enabled, provider.GroupMappings) = (false, Owners));

        Assert.Null(Ask(Config((shared, _) => shared.Enabled = false), off));
        Assert.Contains("\"Owners\" starts as an Admin", Ask(off, Config((_, provider) => provider.GroupMappings = Owners)), StringComparison.Ordinal);
    }

    [Fact]
    public void Turning_on_a_provider_asks_about_the_shared_mappings()
    {
        var off = Config((shared, provider) => (shared.GroupMappings, provider.Enabled) = (Owners, false));
        Assert.Contains("\"Owners\" starts as an Admin", Ask(off, Config((shared, _) => shared.GroupMappings = Owners)), StringComparison.Ordinal);

        // Its own mappings take their place, and dropping them brings the shared ones back.
        var own = Config((shared, provider) => (shared.GroupMappings, provider.GroupMappings) = (Owners, new() { ["Friends"] = GroupLevels.User }));
        Assert.Null(Ask(off, own));
        Assert.NotNull(Ask(own, Config((shared, _) => shared.GroupMappings = Owners)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Updating_groups_on_every_sign_in_asks_about_existing_accounts(bool shared)
    {
        var before = Config((s, _) => s.GroupMappings = Owners);
        var after = Config((s, provider) =>
        {
            (s.GroupMappings, s.UpdateGroupsOnLogin) = (Owners, shared);
            provider.UpdateGroupsOnLogin = shared ? OidcProviderSettings.UpdateGlobal : OidcProviderSettings.UpdateOn;
        });

        Assert.StartsWith("With these settings, everyone in \"Owners\" becomes an Admin at their next single sign-on. Admins control", Ask(before, after), StringComparison.Ordinal);
        Assert.Null(Ask(after, before));
        Assert.Null(Ask(after, after));
    }

    [Fact]
    public void It_doesnt_ask_when_nobody_gains_anything()
    {
        var owners = Config((shared, _) => shared.GroupMappings = Owners);

        Assert.Null(Ask(Config(), Config((shared, _) => shared.GroupMappings = new() { ["Friends"] = GroupLevels.User })));
        Assert.Null(Ask(owners, Config((shared, _) => shared.GroupMappings = new() { ["owners"] = GroupLevels.Admin, ["Friends"] = GroupLevels.User })));
        Assert.Null(Ask(owners, Config((shared, _) => shared.GroupMappings = new() { ["Owners"] = GroupLevels.CoAdmin })));
        Assert.Null(Ask(owners, Config()));
        Assert.Null(Ask(owners, Config((shared, _) => (shared.GroupMappings, shared.Enabled) = (Owners, false))));
        // No new accounts and no updates: a mapping reaches nobody.
        Assert.Null(Ask(Config(), Config((shared, _) => (shared.GroupMappings, shared.AutoCreateUsers) = (Owners, false))));
    }

    [Fact]
    public void It_asks_when_other_people_or_more_rights_are_meant()
    {
        var owners = Config((shared, _) => shared.GroupMappings = Owners);

        Assert.NotNull(Ask(owners, Config((shared, _) => (shared.GroupMappings, shared.GroupClaim) = (Owners, "roles"))));
        Assert.NotNull(Ask(owners, Config((shared, provider) => (shared.GroupMappings, provider.DiscoveryUrl) = (Owners, "https://id.example.net/.well-known/openid-configuration"))));
        Assert.NotNull(Ask(Config((shared, _) => shared.GroupMappings = new() { ["Owners"] = GroupLevels.CoAdmin }), owners));
        Assert.NotNull(Ask(Config((shared, _) => (shared.GroupMappings, shared.AutoCreateUsers) = (Owners, false)), owners));

        Dictionary<string, int> two = new() { ["Owners"] = GroupLevels.Admin, ["Friends"] = GroupLevels.User };
        var lowest = Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode) = (two, OidcSettings.ModeLowest));
        var highest = Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode) = (two, OidcSettings.ModeHighest));
        Assert.NotNull(Ask(lowest, highest));
        Assert.Null(Ask(highest, lowest));
    }

    [Fact]
    public void A_missing_group_counts_as_the_default_one()
    {
        // The group flagged default, which an Admin can make Co-Admin.
        List<Group> coAdmins = [new() { Id = GroupLevels.CoAdmin, Name = "Co-Admin", IsDefault = true }];
        var after = Config((shared, _) => (shared.DefaultGroupId, shared.GroupMappings) = (null, new() { ["Friends"] = 77 }));

        Assert.StartsWith("With these settings, a new account for anyone in \"Friends\" starts as a Co-Admin and a new account for anyone no mapping matches starts as a Co-Admin.",
            OidcAdminRights.Question(Config((shared, _) => shared.Enabled = false), after, coAdmins), StringComparison.Ordinal);
    }

    [Fact]
    public void Ship_needs_the_groups_scope_for_its_mappings()
    {
        Assert.Null(Ask(Ship(false), Ship(true, "openid", "profile")));
        Assert.NotNull(Ask(Ship(true, "openid", "profile"), Ship(true, "openid", "profile", "groups")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Setting_up_ship_asks_about_the_shared_mappings_when_it_sends_groups(bool groups)
    {
        var before = Ship(false);
        before.Global.Enabled = false;
        var after = ShipSignIn.After(before, new ShipSetupRequest("https://ship.example.com", "homeport", null, groups, false, false, null));

        Assert.True(after.IsUsable(OidcPresets.Ship));
        Assert.False(before.Global.Enabled || before.GetProvider(OidcPresets.Ship).Enabled);
        Assert.Equal(groups, Ask(before, after) is not null);
    }

    private static OidcConfig Ship(bool enabled, params string[] scopes) => new(new OidcSettings { Enabled = true, GroupMappings = Owners },
        new Dictionary<string, OidcProviderSettings> { [OidcPresets.Ship] = new() { Enabled = enabled, Scopes = [.. scopes] } });
}
