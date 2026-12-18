using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>
/// Bookmarks for case 56 on HomePort and the fork: the Bookmarks tab and category the plugin's setup routes create, and
/// three bookmarks (one for users, one for Co-Admins and up, one disabled). Disposing removes all of it again, so call
/// it while the plugin is still on.
/// </summary>
public sealed class BookmarkSeed : IAsyncDisposable
{
    private readonly ParityEnvironment _env;
    private readonly Dictionary<string, (List<string> Tabs, bool Category)> _created = [];

    private BookmarkSeed(ParityEnvironment env) => _env = env;

    public string ForUsers { get; } = "Shelf" + FakeInstall.RandomText(8);

    public string ForCoAdmins { get; } = "Vault" + FakeInstall.RandomText(8);

    public string Disabled { get; } = "Attic" + FakeInstall.RandomText(8);

    public static async Task<BookmarkSeed> CreateAsync(ParityEnvironment env)
    {
        var seed = new BookmarkSeed(env);
        try
        {
            foreach (var target in new[] { env.HomePort, env.Fork })
            {
                await seed.CreateOnAsync(target);
            }
        }
        catch
        {
            await seed.DisposeAsync();
            throw;
        }

        return seed;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var target in new[] { _env.HomePort, _env.Fork })
        {
            if (!_created.TryGetValue(target.Name, out var created))
            {
                continue;
            }

            var listed = await SendAsync(target, ParityRequest.Get("/api/v2/plugins/bookmark/tabs") with { WithApiKey = true });
            foreach (var bookmark in Rows(listed, "tabs").Where(b => b?["name"]?.ToString() is { } name && (name == ForUsers || name == ForCoAdmins || name == Disabled)))
            {
                await SendAsync(target, ParityRequest.Delete($"/api/v2/plugins/bookmark/tabs/{bookmark!["id"]}") with { WithApiKey = true });
            }

            if (created.Category)
            {
                foreach (var category in Rows(listed, "categories"))
                {
                    await SendAsync(target, ParityRequest.Delete($"/api/v2/plugins/bookmark/categories/{category!["id"]}") with { WithApiKey = true });
                }
            }

            foreach (var tab in created.Tabs)
            {
                await SendAsync(target, ParityRequest.Delete($"/api/v2/tabs/{tab}") with { WithApiKey = true });
            }
        }
    }

    private async Task CreateOnAsync(ParityTarget target)
    {
        var tab = await SendAsync(target, ParityRequest.Get("/api/v2/plugins/bookmark/setup/tab") with { WithApiKey = true }, expect: 200);
        var tabs = tab.Value("response.message") == "Tab created" && tab.Node("response.data") is JsonArray rows
            ? rows.Select(r => r?["id"]?.ToString() ?? "").Where(id => id.Length > 0).ToList()
            : [];
        // Recorded before anything else can fail, so disposing removes the tab whatever happens next.
        _created[target.Name] = (tabs, false);
        var category = await SendAsync(target, ParityRequest.Get("/api/v2/plugins/bookmark/setup/category") with { WithApiKey = true }, expect: 200);
        _created[target.Name] = (tabs, category.Value("response.message") == "Category created");

        foreach (var name in new[] { ForUsers, ForCoAdmins, Disabled })
        {
            var bookmark = new { name, url = $"https://{name.ToLowerInvariant()}.example.test", image = "fontawesome::bookmark", background_color = "#336699", text_color = "#ffffff" };
            await SendAsync(target, ParityRequest.Post("/api/v2/plugins/bookmark/tabs") with { WithApiKey = true, Json = JsonSerializer.Serialize(bookmark) }, expect: 200);
        }

        // New bookmarks start disabled in the default group; set each one's group and switch it on (or leave it off).
        var listed = await SendAsync(target, ParityRequest.Get("/api/v2/plugins/bookmark/tabs") with { WithApiKey = true }, expect: 200);
        foreach (var (name, groupId, enabled) in new[] { (ForUsers, 4, 1), (ForCoAdmins, 1, 1), (Disabled, 999, 0) })
        {
            var id = Rows(listed, "tabs").Single(b => b?["name"]?.ToString() == name)!["id"];
            var update = JsonSerializer.Serialize(new { group_id = groupId, enabled });
            await SendAsync(target, ParityRequest.Put($"/api/v2/plugins/bookmark/tabs/{id}") with { WithApiKey = true, Json = update }, expect: 200);
        }
    }

    private static IEnumerable<JsonNode?> Rows(ResponseSnapshot listed, string member) =>
        listed.Node($"response.data.{member}") as JsonArray ?? [];

    private static async Task<ResponseSnapshot> SendAsync(ParityTarget target, ParityRequest request, int? expect = null)
    {
        var answer = await target.SendAsync(request, TestContext.Current.CancellationToken);
        return expect is null || answer.Status == expect
            ? answer
            : throw new InvalidOperationException($"{target.Name}: {request} answered {answer}");
    }
}
