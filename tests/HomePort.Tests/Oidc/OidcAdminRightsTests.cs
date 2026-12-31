using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Tests.Oidc;

/// <summary>When the single sign-on pages ask "Give admin rights?" before saving, and what they say.</summary>
public sealed class OidcAdminRightsTests
{
    private static OidcSettings Shared(int? everyoneElse = GroupLevels.User, bool enabled = true, string claim = "groups", params (string Group, int Level)[] mappings) =>
        new() { Enabled = enabled, DefaultGroupId = everyoneElse, GroupClaim = claim, GroupMappings = mappings.ToDictionary(m => m.Group, m => m.Level) };

    [Fact]
    public void It_names_every_group_that_gets_admin_rights()
    {
        var question = OidcAdminRights.Question(Shared(), Shared(GroupLevels.CoAdmin, mappings: [("Owners", GroupLevels.Admin), ("Staff", GroupLevels.Admin), ("Friends", GroupLevels.User)]));

        Assert.StartsWith(
            "With these settings, everyone in \"Owners\" or \"Staff\" becomes an Admin and everyone no mapping matches becomes a Co-Admin at their next single sign-on.",
            question, StringComparison.Ordinal);
        Assert.DoesNotContain("Friends", question, StringComparison.Ordinal);
    }

    [Fact]
    public void It_asks_only_when_who_gets_admin_rights_changes()
    {
        var owners = Shared(mappings: [("Owners", GroupLevels.Admin)]);

        Assert.Null(OidcAdminRights.Question(Shared(), Shared(mappings: [("Friends", GroupLevels.User)])));
        Assert.Null(OidcAdminRights.Question(owners, Shared(mappings: [("Owners", GroupLevels.Admin), ("Friends", GroupLevels.User)])));
        Assert.Null(OidcAdminRights.Question(owners, Shared()));
        Assert.Null(OidcAdminRights.Question(Shared(), Shared(enabled: false, mappings: [("Owners", GroupLevels.Admin)])));

        Assert.NotNull(OidcAdminRights.Question(Shared(enabled: false, mappings: [("Owners", GroupLevels.Admin)]), owners));
        Assert.NotNull(OidcAdminRights.Question(owners, Shared(claim: "roles", mappings: [("Owners", GroupLevels.Admin)])));
        Assert.NotNull(OidcAdminRights.Question(Shared(mappings: [("Owners", GroupLevels.CoAdmin)]), owners));
        Assert.NotNull(OidcAdminRights.Question(null, owners));
    }

    [Fact]
    public void A_providers_own_mappings_are_asked_about_too()
    {
        var plain = new OidcProviderSettings { Enabled = true };
        var owners = new OidcProviderSettings { Enabled = true, GroupMappings = new() { ["Owners"] = GroupLevels.Admin } };

        Assert.Contains("\"Owners\" becomes an Admin", OidcAdminRights.Question(plain, owners), StringComparison.Ordinal);
        Assert.Null(OidcAdminRights.Question(owners, owners));
    }
}
