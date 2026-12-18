using HomePort.Data;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Tests.Oidc;

public sealed class GroupMapperTests
{
    private static readonly Dictionary<string, int> Mappings = new()
    {
        ["Family"] = 4,
        ["Admins"] = GroupLevels.Admin,
        ["power users"] = GroupLevels.PowerUser,
    };

    [Theory]
    [InlineData(OidcSettings.ModeFirst, GroupLevels.User)]
    [InlineData(OidcSettings.ModeHighest, GroupLevels.Admin)]
    [InlineData(OidcSettings.ModeLowest, GroupLevels.User)]
    public void Modes_pick_first_most_or_least_privileged(string mode, int expected) =>
        Assert.Equal(expected, GroupMapper.Map(["unmapped", "family", "Admins", "Power Users"], Mappings, mode));

    [Theory]
    [InlineData("/Admins")]
    [InlineData("/org/team/Admins")]
    [InlineData("CORP\\Admins")]
    [InlineData("admins@corp.example")]
    public void Group_values_match_in_their_common_forms(string value) =>
        Assert.Equal(GroupLevels.Admin, GroupMapper.Map([value], Mappings, OidcSettings.ModeFirst));

    [Fact]
    public void No_match_or_no_mappings_is_null()
    {
        Assert.Null(GroupMapper.Map(["strangers"], Mappings, OidcSettings.ModeFirst));
        Assert.Null(GroupMapper.Map(["Admins"], new Dictionary<string, int>(), OidcSettings.ModeFirst));
    }

    [Fact]
    public void Mapping_text_accepts_organizr_style_string_ids_and_rejects_junk()
    {
        Assert.True(GroupMapper.TryParse("""{"Admins": "0", "Family": 4}""", out var parsed, out _));
        Assert.Equal(new Dictionary<string, int> { ["Admins"] = 0, ["Family"] = 4 }, parsed);
        Assert.True(GroupMapper.TryParse("  ", out var empty, out _));
        Assert.Empty(empty);
        Assert.False(GroupMapper.TryParse("[1, 2]", out _, out var error));
        Assert.NotNull(error);
    }
}
