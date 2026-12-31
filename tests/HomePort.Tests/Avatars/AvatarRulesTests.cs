using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;

namespace HomePort.Tests.Avatars;

public sealed class AvatarRulesTests
{
    private const string ProviderPicture = "https://idp.example.test/pictures/42.png";
    private static readonly string[] GroupImages = ["https://cdn.example.test/groups/users.png", null!];

    private static bool Replaceable(string? current, Func<string, bool>? exists = null) =>
        AvatarRules.IsReplaceable(current, ProviderPicture, GroupImages, exists ?? (_ => true));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("https://www.gravatar.com/avatar/abc?s=100&d=mm")]
    [InlineData("https://secure.gravatar.com/avatar/abc")]
    [InlineData("https://cdn.example.test/groups/users.png")]
    [InlineData(ProviderPicture)]
    [InlineData("images/avatars/0a1b2c.png?v=1234abcd")]
    [InlineData("images/avatars/imported-from-organizr.jpg")]
    public void Empty_gravatar_group_synced_and_provider_pictures_may_be_replaced(string? current) => Assert.True(Replaceable(current));

    [Theory]
    [InlineData("images/avatars/upload-0a1b2c.png?v=1234abcd")]
    [InlineData("https://example.test/me.png")]
    [InlineData("https://notgravatar.com/avatar/abc")]
    [InlineData("images/tabs/me.png")]
    [InlineData("data:image/png;base64,AAAA")]
    public void Pictures_people_picked_are_kept(string current) => Assert.False(Replaceable(current));

    [Fact]
    public void A_local_picture_whose_file_is_gone_may_be_replaced()
    {
        Assert.True(Replaceable("images/avatars/upload-gone.png", _ => false));
        Assert.True(Replaceable("/images/old-avatar.png", _ => false));
        Assert.False(Replaceable("/images/old-avatar.png", _ => true));
    }

    [Theory]
    [InlineData("images/avatars/abc.png?v=1234abcd", "/images/avatars/abc.png?v=1234abcd")]
    [InlineData("images/avatars/abc.png", "/images/avatars/abc.png")]
    [InlineData("images/avatars/abc.png?v=<script>", "/images/avatars/abc.png")]
    [InlineData("images/avatars/../keys.png", null)]
    public void The_menu_shows_stored_pictures_with_their_version(string image, string? expected) =>
        Assert.Equal(expected, PortalMenu.AvatarUrl(image, gravatar: false));
}
