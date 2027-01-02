using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;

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

    /// <summary>A group that a waiting mapping finds gives nothing by another one either, so taking the waiting one away can give more.</summary>
    [Theory]
    [InlineData("taken away", GroupLevels.Admin, true)]
    [InlineData("taken away, shared", GroupLevels.Admin, true)]
    [InlineData("given another group", GroupLevels.Admin, true)]
    [InlineData("taken away", GroupLevels.User, false)]
    [InlineData("its name written another way", GroupLevels.Admin, false)]
    [InlineData("nothing", GroupLevels.Admin, false)]
    public void Taking_a_waiting_mapping_away_asks_when_another_gives_admin_rights(string what, int others, bool asks)
    {
        OidcConfig With(Dictionary<string, int> mappings) => Config((shared, provider) =>
        {
            shared.UpdateGroupsOnLogin = true;
            provider.HeldGroups = ["Crew"];
            if (what == "taken away, shared")
            {
                shared.GroupMappings = mappings;
            }
            else
            {
                provider.GroupMappings = mappings;
            }
        });

        var question = Ask(With(new() { ["Crew"] = GroupLevels.User, ["Owners"] = others }), With(what switch
        {
            "nothing" => new() { ["Crew"] = GroupLevels.User, ["Owners"] = others },
            "its name written another way" => new() { [" crew"] = GroupLevels.User, ["Owners"] = others },
            "given another group" => new() { ["Crew"] = GroupLevels.Admin, ["Owners"] = others },
            _ => new() { ["Owners"] = others },
        }));

        Assert.Equal(asks, question is not null);
        if (asks)
        {
            Assert.StartsWith("With these settings, everyone in \"Owners\" becomes an Admin at their next single sign-on. Admins control", question, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Every_setting_is_asked_about_or_known_to_give_nobody_rights()
    {
        // A new setting makes this fail: decide whether it can change who somebody is, their groups or what those give. If it
        // can, it belongs in OidcAdminRights; if it can't, here.
        Assert.Equal(
            [nameof(OidcSettings.AutoRedirect), nameof(OidcSettings.AutoRedirectLogoutUrl), nameof(OidcSettings.AutoRedirectProvider), nameof(OidcSettings.Other)],
            Silent((shared, _) => shared));
        Assert.Equal(
            [
                nameof(OidcProviderSettings.BackChannelChosen), nameof(OidcProviderSettings.BackChannelLogout), nameof(OidcProviderSettings.ClientAuth),
                nameof(OidcProviderSettings.ClientSecretExpires), nameof(OidcProviderSettings.ClientSecretFile), nameof(OidcProviderSettings.ConnectedShip), nameof(OidcProviderSettings.ConnectionChanged), nameof(OidcProviderSettings.FrontChannelLogout), nameof(OidcProviderSettings.HeldFor), nameof(OidcProviderSettings.Name),
                nameof(OidcProviderSettings.Other), nameof(OidcProviderSettings.RecheckHours), nameof(OidcProviderSettings.SecretConnected), nameof(OidcProviderSettings.SignOutAtProvider), nameof(OidcProviderSettings.SignOutChosen), nameof(OidcProviderSettings.TrustProviderTwoFactor),
                nameof(OidcProviderSettings.TwoFactor), nameof(OidcProviderSettings.TwoFactorAcr),
            ],
            Silent((_, provider) => provider));

        static string[] Silent(Func<OidcSettings, OidcProviderSettings, object> which)
        {
            var type = which(new(), new()).GetType();
            return [.. type.GetProperties().Where(p => p.CanWrite).Where(property =>
            {
                var before = Linking();
                var after = Linking((shared, provider) =>
                {
                    var target = which(shared, provider);
                    property.SetValue(target, Other(property.PropertyType, property.GetValue(target), property.Name));
                });
                // One way round is enough: a switch may only give rights when it goes on.
                return Ask(before, after) is null && Ask(after, before) is null;
            }).Select(p => p.Name).Order(StringComparer.Ordinal)];
        }

        static object? Other(Type type, object? value, string name) => value switch
        {
            _ when type == typeof(int?) => GroupLevels.CoAdmin,
            bool on => !on,
            int number => number + 1,
            Dictionary<string, int> => new Dictionary<string, int> { ["Staff"] = GroupLevels.Admin },
            _ when name == nameof(OidcSettings.Other) => new Dictionary<string, System.Text.Json.JsonElement> { ["newer"] = default },
            IdentityMapping => new IdentityMapping { Email = "other" },
            _ when name == nameof(OidcProviderSettings.UpdateGroupsOnLogin) => OidcProviderSettings.UpdateOn,
            _ when type == typeof(string) => "other",
            _ when name == nameof(OidcProviderSettings.HeldGroups) => new List<string> { "Owners" },
            _ when type == typeof(List<string>) => new List<string> { "other" },
            _ when type == typeof(DateOnly?) => new DateOnly(2030, 1, 1),
            _ when type == typeof(DateTime?) => new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => throw new InvalidOperationException($"{name} is a {type}: say here what to change it to."),
        };

        static OidcConfig Linking(Action<OidcSettings, OidcProviderSettings>? edit = null) => Config((shared, provider) =>
        {
            (shared.GroupMappings, provider.LinkAdmins) = (Owners, true);
            edit?.Invoke(shared, provider);
        });
    }

    [Fact]
    public void It_doesnt_ask_about_the_few_changes_that_raise_nobody()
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
        // Also where it happens to give less: only the short list goes without the question.
        Assert.NotNull(Ask(highest, lowest));
    }

    [Theory]
    [InlineData(OidcSettings.ModeLowest)]
    [InlineData(OidcSettings.ModeFirst)]
    [InlineData(OidcSettings.ModeHighest)]
    public void Taking_away_an_ordinary_mapping_asks_while_another_gives_admin_rights(string mode)
    {
        OidcConfig With(Dictionary<string, int> mappings) => Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode, shared.UpdateGroupsOnLogin) = (mappings, mode, true));
        var both = With(new() { ["Owners"] = GroupLevels.Admin, ["Friends"] = GroupLevels.User });

        Assert.NotNull(Ask(both, With(Owners)));
        Assert.NotNull(Ask(both, With(new() { ["Owners"] = GroupLevels.Admin, ["Family"] = GroupLevels.User })));
        // The other way round it only gets less.
        Assert.Null(Ask(With(Owners), both));
        Assert.Null(Ask(both, both));
    }

    [Fact]
    public void Taking_away_a_co_admin_mapping_can_make_somebody_an_admin()
    {
        OidcConfig With(Dictionary<string, int> mappings) => Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode) = (mappings, OidcSettings.ModeLowest));

        Assert.Contains("starts as an Admin", Ask(With(new() { ["Owners"] = GroupLevels.Admin, ["Staff"] = GroupLevels.CoAdmin }), With(Owners)), StringComparison.Ordinal);
    }

    [Fact]
    public void Taking_away_a_mapping_asks_when_everybody_else_gets_admin_rights()
    {
        OidcConfig With(Dictionary<string, int> mappings, string claim = "groups") =>
            Config((shared, _) => (shared.GroupMappings, shared.DefaultGroupId, shared.GroupClaim) = (mappings, GroupLevels.CoAdmin, claim));
        Dictionary<string, int> friends = new() { ["Friends"] = GroupLevels.User };

        Assert.Contains("no mapping matches starts as a Co-Admin", Ask(With(friends), With([])), StringComparison.Ordinal);
        Assert.NotNull(Ask(With(friends), With(friends, "roles")));
        Assert.Null(Ask(With([]), With(friends)));
    }

    [Theory]
    [InlineData("/guests/admins")]
    [InlineData("guests/admins")]
    [InlineData("DOMAIN\\admins")]
    [InlineData("admins@example.com")]
    [InlineData("/guests/DOMAIN\\admins@example.com")]
    public void Taking_away_a_more_specific_name_asks_in_every_mode(string specific)
    {
        foreach (var mode in new[] { OidcSettings.ModeHighest, OidcSettings.ModeLowest, OidcSettings.ModeFirst })
        {
            OidcConfig With(Dictionary<string, int> mappings) =>
                Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode, shared.UpdateGroupsOnLogin) = (mappings, mode, true));
            var both = With(new() { [specific] = GroupLevels.User, ["admins"] = GroupLevels.Admin });
            var one = With(new() { ["admins"] = GroupLevels.Admin });

            Assert.Contains("everyone in \"admins\" becomes an Admin", Ask(both, one), StringComparison.Ordinal);
            Assert.Null(Ask(one, both));
            Assert.Null(Ask(both, both));
        }
    }

    [Fact]
    public void Taking_away_a_name_asks_however_a_value_was_read()
    {
        // "/owners@example.com/staff" is looked up as its last part, and then as what comes before the @.
        OidcConfig With(Dictionary<string, int> mappings) => Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode) = (mappings, OidcSettings.ModeHighest));
        Dictionary<string, int> owners = new() { ["/owners"] = GroupLevels.Admin };
        Dictionary<string, int> both = new(owners) { ["staff"] = GroupLevels.User };
        Assert.Equal(GroupLevels.User, GroupMapper.Map(["/owners@example.com/staff"], both, OidcSettings.ModeHighest));
        Assert.Equal(GroupLevels.Admin, GroupMapper.Map(["/owners@example.com/staff"], owners, OidcSettings.ModeHighest));

        Assert.Contains("\"/owners\" starts as an Admin", Ask(With(both), With(owners)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_mapping_to_a_group_thats_gone_only_goes_without_the_question_unchanged()
    {
        // Its number still counts when the highest is picked, and then it gives the default group.
        static OidcConfig With(int owners) => Config((shared, _) =>
            (shared.GroupMappings, shared.GroupMappingMode, shared.DefaultGroupId) = (new() { ["Owners"] = owners, ["Friends"] = 77 }, OidcSettings.ModeHighest, GroupLevels.Admin));

        Assert.Null(Ask(With(GroupLevels.CoAdmin), With(GroupLevels.CoAdmin)));
        Assert.NotNull(Ask(With(GroupLevels.CoAdmin), With(GroupLevels.User)));
    }

    [Fact]
    public void While_a_provider_links_admins_anything_that_kept_one_out_or_lowered_them_asks()
    {
        static OidcConfig With(Action<OidcSettings, OidcProviderSettings>? edit = null) => Config((shared, provider) =>
        {
            (shared.GroupMappings, shared.UpdateGroupsOnLogin, provider.LinkAdmins, provider.TrustUsernames) = (new() { ["Friends"] = GroupLevels.User }, true, true, true);
            edit?.Invoke(shared, provider);
        });

        Assert.Null(Ask(With(), With()));
        Assert.Null(Ask(With(), With((_, provider) => provider.Name = "Our sign-in")));
        Assert.Null(Ask(With(), With((_, provider) => provider.LinkAdmins = false)));
        Assert.NotNull(Ask(With(), With((shared, _) => shared.GroupMappings = [])));
        Assert.NotNull(Ask(With(), With((shared, _) => shared.UpdateGroupsOnLogin = false)));
        Assert.NotNull(Ask(With(), With((_, provider) => provider.TrustUsernames = false)));
        Assert.NotNull(Ask(With(), With((_, provider) => provider.Scopes = ["openid", "email"])));
    }

    [Fact]
    public void Names_that_only_meet_in_one_value_ask_too()
    {
        // DOMAIN\admins@example.com is looked up as admins@example.com before DOMAIN\admins.
        OidcConfig With(Dictionary<string, int> mappings) => Config((shared, _) => (shared.GroupMappings, shared.GroupMappingMode) = (mappings, OidcSettings.ModeHighest));
        Dictionary<string, int> one = new() { ["DOMAIN\\admins"] = GroupLevels.Admin };

        Assert.NotNull(Ask(With(new(one) { ["admins@example.com"] = GroupLevels.User }), With(one)));
    }

    [Fact]
    public void Letting_a_provider_link_admins_by_itself_asks()
    {
        OidcConfig With(bool link, bool trust = false, bool on = true) =>
            Config((shared, provider) => (shared.Enabled, provider.LinkAdmins, provider.TrustUsernames) = (on, link, trust));

        Assert.StartsWith("With these settings, whoever has an Admin's or Co-Admin's user name or email at Single sign-on can sign in as them. Admins control",
            Ask(With(false), With(true)), StringComparison.Ordinal);
        Assert.NotNull(Ask(With(true), With(true, trust: true)));
        Assert.NotNull(Ask(With(true, on: false), With(true)));
        Assert.NotNull(Ask(With(true, trust: true), With(true)));
        Assert.Null(Ask(With(false), With(true, on: false)));
    }

    [Fact]
    public void Finding_admins_by_their_email_asks_when_a_provider_links_them()
    {
        OidcConfig With(bool email, bool link = true) => Config((shared, provider) => (shared.LinkExistingUsers, provider.LinkAdmins) = (email, link));

        Assert.Contains("can sign in as them", Ask(With(false), With(true)), StringComparison.Ordinal);
        Assert.Null(Ask(With(true), With(false)));
        Assert.Null(Ask(With(false, link: false), With(true, link: false)));
    }

    [Fact]
    public void Another_client_or_another_way_to_hear_of_groups_is_asked_about_as_other_people()
    {
        OidcConfig With(Action<OidcProviderSettings>? edit = null, string preset = Generic)
        {
            var provider = new OidcProviderSettings { Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" };
            edit?.Invoke(provider);
            return new(new OidcSettings { Enabled = true, GroupMappings = Owners }, new Dictionary<string, OidcProviderSettings> { [preset] = provider });
        }

        Assert.Contains("\"Owners\"", Ask(With(), With(p => p.ClientId = "other")), StringComparison.Ordinal);
        Assert.Null(Ask(With(), With(p => p.ClientId = " homeport ")));
        Assert.NotNull(Ask(With(), With(p => p.Scopes = ["openid", "profile", "email", "memberships"])));
        Assert.NotNull(Ask(With(), With(p => p.Scopes = ["openid", "profile"])));
        Assert.Null(Ask(With(), With(p => p.Scopes = ["email", "profile", "openid"])));
        // With pinned keys only the signed token counts, without them the unsigned answer wins: either may name other groups.
        Assert.NotNull(Ask(With(p => p.PinnedKeys = ["key"]), With()));
        Assert.NotNull(Ask(With(), With(p => p.PinnedKeys = ["key"])));
        Assert.NotNull(Ask(With(p => p.PinnedKeys = ["key"]), With(p => p.PinnedKeys = ["key", "another"])));
        Assert.Null(Ask(With(p => p.PinnedKeys = ["key", "another"]), With(p => p.PinnedKeys = ["key"])));
        Assert.NotNull(Ask(With(p => p.IdTokenOnly = true, OidcPresets.Entra), With(preset: OidcPresets.Entra)));
        Assert.NotNull(Ask(With(preset: OidcPresets.Entra), With(p => p.IdTokenOnly = true, OidcPresets.Entra)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pinning_keys_or_not_asks_when_a_provider_links_admins(bool pin)
    {
        static OidcConfig With(bool pinned, bool link = true) => Config((_, provider) => (provider.LinkAdmins, provider.PinnedKeys) = (link, pinned ? ["key"] : []));

        Assert.Contains("can sign in as them", Ask(With(!pin), With(pin)), StringComparison.Ordinal);
        Assert.Null(Ask(With(!pin, link: false), With(pin, link: false)));
    }

    [Fact]
    public void Asking_for_the_email_or_not_asks_when_a_provider_links_admins()
    {
        static OidcConfig With(params string[] scopes) => Config((_, provider) => (provider.LinkAdmins, provider.Scopes) = (true, [.. scopes]));

        Assert.Contains("can sign in as them", Ask(With("openid"), With("openid", "email")), StringComparison.Ordinal);
        Assert.NotNull(Ask(With("openid", "email"), With("openid")));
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
