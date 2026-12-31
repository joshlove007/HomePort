using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Tests.Oidc;

/// <summary>A made-up SHIP that answers the directory feed the way its contract says, with made-up people.</summary>
internal sealed class FakeShipFeed : HttpMessageHandler
{
    public const string Token = "synthetic-feed-token-456";

    public List<Dictionary<string, object?>> Items { get; } = [];

    /// <summary>Items on a page, however many HomePort asks for.</summary>
    public int PageSize { get; set; } = 2;

    /// <summary>Answers a request itself; null leaves it to the feed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Instead { get; set; }

    /// <summary>Whether pages carry totals; a SHIP from before they existed doesn't.</summary>
    public bool Totals { get; set; } = true;

    /// <summary>Runs before each page, for a change while HomePort is reading.</summary>
    public Action? BeforePage { get; set; }

    public List<Uri> Requests { get; } = [];

    public Dictionary<string, string> TokenForm { get; private set; } = [];

    public Guid Person(string username, bool enabled = true, bool locked = false, string? email = null, Guid? id = null)
    {
        var person = id ?? Guid.NewGuid();
        Items.Add(new()
        {
            ["type"] = "user",
            ["id"] = person.ToString(),
            ["username"] = username,
            ["displayName"] = username,
            ["email"] = email,
            ["enabled"] = enabled,
            ["locked"] = locked,
            ["changedAt"] = "2026-01-01T00:00:00Z",
            ["somethingNew"] = 1,
        });
        return person;
    }

    public Guid Group(string? name, Guid[] members, Guid[]? groups = null, Guid? id = null)
    {
        var group = id ?? Guid.NewGuid();
        Items.Add(new()
        {
            ["type"] = "group",
            ["id"] = group.ToString(),
            ["name"] = name,
            ["members"] = members,
            ["memberGroups"] = groups ?? [],
            ["hidden"] = name is null,
            ["changedAt"] = "2026-01-01T00:00:00Z",
        });
        return group;
    }

    /// <summary>What SHIP does today with a group it can't find: it's gone, and its parents don't mention it either.</summary>
    public void Drop(Guid group)
    {
        Items.RemoveAll(i => (string)i["id"]! == group.ToString());
        foreach (var item in Items.Where(i => i.ContainsKey("memberGroups")))
        {
            item["memberGroups"] = ((Guid[])item["memberGroups"]!).Where(g => g != group).ToArray();
        }
    }

    /// <summary>The feed as HomePort reads it, without the HTTP part.</summary>
    public ShipSnapshot Snapshot()
    {
        var builder = new ShipSnapshotBuilder();
        builder.Add(JsonSerializer.SerializeToElement(new { items = Items, next = (string?)null, cursor = "c" }));
        return builder.Build();
    }

    public static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!;
        Requests.Add(url);
        if (url.AbsolutePath == "/oidc/token")
        {
            TokenForm = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value.ToString());
        }

        if (Instead?.Invoke(request) is { } instead)
        {
            return instead;
        }

        if (url.AbsolutePath == "/oidc/token")
        {
            return Json(new { access_token = Token, token_type = "Bearer", expires_in = 300, scope = ShipFeed.Scope });
        }

        Assert.Equal("/api/directory/v1/snapshot", url.AbsolutePath);
        Assert.Equal(Token, request.Headers.Authorization?.Parameter);
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.All(query.Keys, key => Assert.True(key is "page" or "limit", key));
        BeforePage?.Invoke();
        var page = query.TryGetValue("page", out var token) ? int.Parse(token.ToString()[1..], System.Globalization.CultureInfo.InvariantCulture) : 0;
        var next = (page + 1) * PageSize < Items.Count ? $"p{page + 1}" : null;
        var body = new Dictionary<string, object?> { ["items"] = Items.Skip(page * PageSize).Take(PageSize), ["next"] = next, ["cursor"] = "c1" };
        if (Totals)
        {
            var people = Items.Count(i => (string)i["type"]! == "user");
            body["totals"] = new { people, groups = Items.Count - people };
        }

        return Json(body);
    }
}
