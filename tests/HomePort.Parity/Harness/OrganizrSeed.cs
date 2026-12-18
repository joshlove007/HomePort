using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>Adds the fake groups, categories, users and tabs to an installed Organizr through its API, with the API key.</summary>
public static class OrganizrSeed
{
    public static async Task SeedAsync(HttpClient client, FakeInstall install, CancellationToken cancellationToken)
    {
        foreach (var group in install.CustomGroups)
        {
            await SendAsync(client, install, HttpMethod.Post, "api/v2/groups", new { group = group.Name, image = group.Image }, cancellationToken);
        }

        foreach (var category in install.Categories)
        {
            await SendAsync(client, install, HttpMethod.Post, "api/v2/categories", new { category = category.Name, image = category.Image }, cancellationToken);
        }

        // New users get the default group (4); others are moved afterwards.
        foreach (var user in install.Users)
        {
            await SendAsync(client, install, HttpMethod.Post, "api/v2/users", new { username = user.Username, password = user.Password, email = user.Email }, cancellationToken);
        }

        foreach (var user in install.Users.Where(u => u.GroupId != FakeInstall.BuiltInGroups.Single(g => g.IsDefault).GroupId))
        {
            await SendAsync(client, install, HttpMethod.Put, $"api/v2/users/{install.UserId(user.Username)}", new { group_id = user.GroupId }, cancellationToken);
        }

        foreach (var tab in install.Tabs)
        {
            var body = new
            {
                name = tab.Name,
                url = tab.Url,
                image = tab.Image,
                category_id = tab.CategoryId,
                group_id = tab.GroupId,
                enabled = tab.Enabled ? 1 : 0,
                type = (int)tab.Type,
                order = tab.Order,
            };
            await SendAsync(client, install, HttpMethod.Post, "api/v2/tabs", body, cancellationToken);
        }

        await VerifyUsersAsync(client, install, cancellationToken);
    }

    private static async Task SendAsync(HttpClient client, FakeInstall install, HttpMethod method, string path, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Token", install.ApiKey);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);
            throw new InvalidOperationException($"Seeding {method} /{path} answered {(int)response.StatusCode}: {json?["response"]?["message"]}");
        }
    }

    // User ids and groups are what most cases rely on, so check them before any test runs.
    private static async Task VerifyUsersAsync(HttpClient client, FakeInstall install, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/v2/users");
        request.Headers.Add("Token", install.ApiKey);
        using var response = await client.SendAsync(request, cancellationToken);
        var data = (await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken))?["response"]?["data"];

        // The spec says {"users": [...]}; the containers answer with the bare list. Accept both.
        var users = (data as JsonArray ?? data?["users"] as JsonArray) ?? throw new InvalidOperationException("Seeding: GET /api/v2/users returned no users.");
        foreach (var user in install.Users)
        {
            var row = users.SingleOrDefault(u => u?["username"]?.ToString() == user.Username);
            if (row is null || row["id"]?.ToString() != install.UserId(user.Username).ToString(System.Globalization.CultureInfo.InvariantCulture)
                || row["group_id"]?.ToString() != user.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                throw new InvalidOperationException($"Seeding: user {user.Username} doesn't have the expected id and group.");
            }
        }
    }
}
