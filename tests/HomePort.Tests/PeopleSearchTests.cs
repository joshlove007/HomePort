using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Components.Portal;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

/// <summary>People in Ctrl+K: for Co-Admins and up only, with the rights they have now.</summary>
public sealed class PeopleSearchTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PeopleSearchTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> AskAsync(HttpClient client, string query) =>
        client.PostAsJsonAsync(new Uri(PeopleSearch.Path, UriKind.Relative), new { query }, Ct);

    private static async Task<List<string>> NamesAsync(HttpClient client, string query)
    {
        using var response = await AskAsync(client, query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return [.. body.RootElement.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("name").GetString()!)];
    }

    private async Task<User> PersonAsync(string username, string? name = null, string? email = null)
    {
        var user = await _factory.AddUserAsync(username, GroupLevels.User);
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, name).SetProperty(x => x.Email, email), Ct));
        return user;
    }

    [Theory]
    [InlineData(GroupLevels.Admin)]
    [InlineData(GroupLevels.CoAdmin)]
    public async Task Admins_and_Co_Admins_find_people_by_name_user_name_and_email_best_first(int group)
    {
        var tag = "q" + group;
        await PersonAsync(tag + "zoe", email: $"{tag}mail@example.com");
        await PersonAsync("x" + tag + "inside");
        await PersonAsync("ann" + group, $"Ann {tag}lee");
        await PersonAsync("plain" + group, email: $"{tag}@example.com");
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("finder" + group, group));

        Assert.Equal([tag + "zoe", $"Ann {tag}lee", "x" + tag + "inside", "plain" + group], await NamesAsync(client, $" {tag.ToUpperInvariant()} "));
        Assert.Empty(await NamesAsync(client, "q"));
        Assert.Empty(await NamesAsync(client, "nobody-like-this"));
    }

    [Fact]
    public async Task Accents_dont_matter_a_hit_opens_the_person_on_the_Users_page_and_a_list_stays_short()
    {
        var jose = await PersonAsync("accent1", "José Example");
        for (var i = 0; i < PeopleSearch.MaxResults + 2; i++)
        {
            await PersonAsync("crowd" + i);
        }

        var hit = Assert.Single(await _factory.QueryAsync(db => PeopleSearch.FindAsync(db, "jose ex", Ct)));
        Assert.Equal(new PeopleSearch.Hit("José Example", "accent1", $"/admin/users?person={jose.Id}", Starts: true), hit);
        Assert.False(Assert.Single(await _factory.QueryAsync(db => PeopleSearch.FindAsync(db, "ose ex", Ct))).Starts);
        Assert.Equal(PeopleSearch.MaxResults, (await _factory.QueryAsync(db => PeopleSearch.FindAsync(db, "crowd", Ct))).Count);
    }

    [Theory]
    [InlineData(GroupLevels.PowerUser)]
    [InlineData(GroupLevels.User)]
    public async Task Ordinary_people_get_the_same_refusal_whoever_they_ask_for_and_no_sign_of_the_search(int group)
    {
        await PersonAsync("secret" + group);
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("curious" + group, group));

        using var exists = await AskAsync(client, "secret" + group);
        using var not = await AskAsync(client, "nobody-like-this");

        Assert.Equal(HttpStatusCode.Forbidden, exists.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, not.StatusCode);
        Assert.Equal(await exists.Content.ReadAsStringAsync(Ct), await not.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain("data-hp-people", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Guests_and_people_who_are_no_longer_Co_Admins_find_nobody()
    {
        using var guest = _factory.AnonymousClient();
        using var refused = await AskAsync(guest, "alex");
        Assert.False(refused.IsSuccessStatusCode);

        var admin = await _factory.AddUserAsync("was-co-admin", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);
        Assert.Contains("data-hp-people", await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct), StringComparison.Ordinal);
        Assert.Equal(["was-co-admin"], await NamesAsync(client, "was-co"));

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User), Ct));

        using var now = await AskAsync(client, "was-co");
        Assert.Equal(HttpStatusCode.Forbidden, now.StatusCode);
    }
}
