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

    /// <summary>What a removal in the changes says; "deleted" unless set.</summary>
    public Dictionary<Guid, string> Reasons { get; } = [];

    /// <summary>What the feed had when it gave out each cursor.</summary>
    private readonly List<Dictionary<string, string>> _moments = [];

    private string? _snapshotCursor;

    /// <summary>Forgets every cursor, as a SHIP that was restarted does.</summary>
    public void ForgetCursors()
    {
        _moments.Clear();
        _start += 1000;
    }

    // So a cursor from before never means something again.
    private int _start = 1;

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

    /// <summary>Takes somebody out of one group.</summary>
    public void Leave(string group, Guid person)
    {
        var item = Items.Single(i => i.GetValueOrDefault("name") as string == group);
        item["members"] = ((Guid[])item["members"]!).Where(m => m != person).ToArray();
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

        Assert.Equal(Token, request.Headers.Authorization?.Parameter);
        var query = QueryHelpers.ParseQuery(url.Query);
        if (url.AbsolutePath == "/api/directory/v1/changes")
        {
            return Changes(query["cursor"].ToString());
        }

        Assert.Equal("/api/directory/v1/snapshot", url.AbsolutePath);
        Assert.All(query.Keys, key => Assert.True(key is "page" or "limit", key));
        BeforePage?.Invoke();
        // A page token is where the page starts, whatever the size asked for.
        var from = query.TryGetValue("page", out var token) ? int.Parse(token.ToString()[1..], System.Globalization.CultureInfo.InvariantCulture) : 0;
        var size = Math.Min(PageSize, int.Parse(query["limit"].ToString(), System.Globalization.CultureInfo.InvariantCulture));
        var next = from + size < Items.Count ? $"p{from + size}" : null;
        var body = new Dictionary<string, object?> { ["items"] = Items.Skip(from).Take(size), ["next"] = next, ["cursor"] = from == 0 ? _snapshotCursor = Cursor() : _snapshotCursor };
        if (Totals)
        {
            var people = Items.Count(i => (string)i["type"]! == "user");
            body["totals"] = new { people, groups = Items.Count - people };
        }

        return Json(body);
    }

    // The cursor for the feed as it is now.
    private string Cursor()
    {
        var now = Items.ToDictionary(i => (string)i["id"]!, i => JsonSerializer.Serialize(i));
        if (_moments.Count == 0 || !_moments[^1].OrderBy(m => m.Key, StringComparer.Ordinal).SequenceEqual(now.OrderBy(m => m.Key, StringComparer.Ordinal)))
        {
            _moments.Add(now);
        }

        return $"c{_start + _moments.Count - 1}";
    }

    private HttpResponseMessage Changes(string cursor)
    {
        var at = int.Parse(cursor[1..], System.Globalization.CultureInfo.InvariantCulture) - _start;
        if (at < 0 || at >= _moments.Count)
        {
            return Json(new { error = "resync_required", reason = "cursor_expired" }, HttpStatusCode.Gone);
        }

        var before = _moments[at];
        var next = Cursor();
        var now = _moments[^1];
        object[] items =
        [
            .. Items.Where(i => before.GetValueOrDefault((string)i["id"]!) != now[(string)i["id"]!]),
            .. before.Where(b => !now.ContainsKey(b.Key)).Select(b => new
            {
                type = b.Value.Contains("\"type\":\"user\"", StringComparison.Ordinal) ? "user" : "group",
                id = b.Key,
                deleted = true,
                reason = Reasons.GetValueOrDefault(Guid.Parse(b.Key), "deleted"),
            }),
        ];
        return Json(new { items, cursor = next, more = false });
    }
}
