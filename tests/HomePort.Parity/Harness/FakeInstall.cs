using System.Security.Cryptography;
using HomePort.Data;

namespace HomePort.Parity;

/// <summary>
/// The synthetic install every target gets: the same groups, users, categories and tabs, and install secrets that are
/// random for each run. Nothing here comes from a real install. Users use the spec's test names (compatibility.md §E).
/// </summary>
public sealed class FakeInstall
{
    /// <summary>Install UUID; the session cookie is <c>organizr_token_&lt;uuid&gt;</c>.</summary>
    public string Uuid { get; } = Guid.NewGuid().ToString();

    /// <summary>Install secret (3-30 characters) that signs session tokens and encrypts password-type settings.</summary>
    public string OrganizrHash { get; } = RandomText(24);

    /// <summary>The 20-character API key, <c>K</c> in compatibility.md §E.</summary>
    public string ApiKey { get; } = RandomText(20);

    /// <summary>Created in this order, so user ids are 1, 2, 3 on every target.</summary>
    public IReadOnlyList<FakeUser> Users { get; } =
    [
        new("admin", "admin@example.test", RandomText(16), GroupLevels.Admin),
        new("alice", "alice@example.test", RandomText(16), GroupLevels.User),
        new("bob", "bob@example.test", RandomText(16), GroupLevels.CoAdmin),
    ];

    /// <summary>The install's own groups (Organizr levels). Custom groups come after them.</summary>
    public static IReadOnlyList<FakeGroup> BuiltInGroups { get; } =
    [
        new("Admin", GroupLevels.Admin, "fontawesome::user-secret"),
        new("Co-Admin", GroupLevels.CoAdmin, "fontawesome::user-shield"),
        new("Super User", GroupLevels.SuperUser, "fontawesome::user-tie"),
        new("Power User", GroupLevels.PowerUser, "fontawesome::user-plus"),
        new("User", GroupLevels.User, "fontawesome::user", IsDefault: true),
        new("Guest", GroupLevels.Guest, "fontawesome::user-clock"),
    ];

    /// <summary>Added through the API; Organizr numbers a new group highest + 1, which is 5 here.</summary>
    public IReadOnlyList<FakeGroup> CustomGroups { get; } = [new("Family", 5, "fontawesome::house-user")];

    /// <summary>The "Unsorted" category every install starts with.</summary>
    public static FakeCategory Unsorted { get; } = new("Unsorted", 0, 1, "fontawesome::folder", IsDefault: true);

    /// <summary>Added through the API; Organizr numbers a new category highest + 1, which is 1 here.</summary>
    public IReadOnlyList<FakeCategory> Categories { get; } = [new("Streaming", 1, 2, "fontawesome::film")];

    /// <summary>The internal tabs a fresh install has (data-model.md §5, tabs). Ids 1 and 2.</summary>
    public static IReadOnlyList<FakeTab> BuiltInTabs { get; } =
    [
        new("Settings", "api/v2/page/settings", 0, GroupLevels.CoAdmin, Enabled: true, TabType.Internal, "fontawesome::cog", 1),
        new("Homepage", "api/v2/page/homepage", 0, GroupLevels.User, Enabled: false, TabType.Internal, "fontawesome::home", 2),
    ];

    /// <summary>Added through the API in this order, so ids start at 3. Names don't contain each other (forward auth matches by substring).</summary>
    public IReadOnlyList<FakeTab> Tabs { get; } =
    [
        new("Movies", "https://movies.example.test", 1, GroupLevels.SuperUser, Enabled: true, TabType.Iframe, "fontawesome::film", 3),
        new("Photos", "https://photos.example.test", 0, GroupLevels.User, Enabled: true, TabType.Iframe, "fontawesome::image", 4),
        new("Welcome", "https://welcome.example.test", 0, GroupLevels.Guest, Enabled: true, TabType.NewWindow, "fontawesome::door-open", 5),
        new("Toolbox", "https://tools.example.test", 0, GroupLevels.Admin, Enabled: true, TabType.NewWindow, "fontawesome::wrench", 6),
        new("Archive", "https://archive.example.test", 0, GroupLevels.User, Enabled: false, TabType.Iframe, "fontawesome::box-archive", 7),
    ];

    public FakeUser User(string username) => Users.Single(u => u.Username == username);

    /// <summary>1-based, in creation order.</summary>
    public int UserId(string username) => Users.ToList().FindIndex(u => u.Username == username) + 1;

    public FakeTab Tab(string name) => Tabs.Single(t => t.Name == name);

    /// <summary>Random letters and digits: Organizr's API key must be exactly 20 alphanumerics.</summary>
    public static string RandomText(int length) =>
        new(RandomNumberGenerator.GetItems<char>("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", length));
}

public sealed record FakeUser(string Username, string Email, string Password, int GroupId);

public sealed record FakeGroup(string Name, int GroupId, string Image, bool IsDefault = false);

public sealed record FakeCategory(string Name, int CategoryId, int Order, string Image, bool IsDefault = false);

public sealed record FakeTab(string Name, string Url, int CategoryId, int GroupId, bool Enabled, TabType Type, string Image, int Order);
