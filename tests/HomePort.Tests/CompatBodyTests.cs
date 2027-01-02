using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

/// <summary>JSON sent to <c>/api/v2</c> that can't be read is refused before the route does anything; no body at all still means no fields.</summary>
public sealed class CompatBodyTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    public static TheoryData<string, string, string> Unreadable()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (method, path) in new[]
        {
            ("POST", "login"), ("POST", "users/recover"), ("PUT", "config"), ("POST", "tabs"), ("PUT", "tabs"), ("PUT", "tabs/{tab}"),
            ("POST", "categories"), ("PUT", "categories"), ("PUT", "categories/{category}"), ("POST", "groups"), ("PUT", "groups/1"), ("POST", "users"), ("POST", "ping"),
            ("POST", "test/iframe"), ("POST", "test/cron"), ("POST", "2fa"), ("PUT", "2fa"), ("DELETE", "2fa"),
        })
        {
            data.Add(method, path, "{not json");
            data.Add(method, path, """{"name":"Example","other":["\ud800"]}""");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task A_body_that_cant_be_read_is_refused(string method, string path, string body)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        var (tab, category) = await factory.QueryAsync(async db =>
        {
            var (tab, category) = (new Tab { Name = CompatCalls.Unique("tab"), Url = "https://app.example.test" }, new Category { CategoryId = 1000 + await db.Categories.CountAsync(), Name = CompatCalls.Unique("category") });
            db.AddRange(tab, category);
            await db.SaveChangesAsync();
            return (tab.Id, category.Id);
        });
        path = path.Replace("{tab}", $"{tab}", StringComparison.Ordinal).Replace("{category}", $"{category}", StringComparison.Ordinal);
        var before = await StateAsync();

        (await SendAsync(client, method, path, Encoding.UTF8.GetBytes(body))).AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableMessage);

        Assert.Equal(before, await StateAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n")]
    [InlineData("{}")]
    [InlineData("\ufeff{}")]
    [InlineData("[]")]
    public async Task An_empty_body_still_has_no_fields(string body)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        var bytes = Encoding.UTF8.GetBytes(body);

        (await SendAsync(client, "POST", "test/iframe", bytes)).AssertError(HttpStatusCode.UnprocessableEntity, "url was not supplied");
        (await SendAsync(client, "PUT", "config", bytes)).AssertError(HttpStatusCode.Conflict, "No data submitted");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(client, "POST", "categories", bytes)).Status);
    }

    /// <summary>A script that forgot the content type, or whose tool sends another one: what it sent counts all the same.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("application/vnd.api+json")]
    public async Task JSON_sent_as_something_else_is_read_as_JSON(string? type)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        var (made, renamed) = (CompatCalls.Unique("made"), CompatCalls.Unique("renamed"));
        byte[] Sent(string name) => Encoding.UTF8.GetBytes("\ufeff " + $$"""{"category":"{{name}}","image":"plugins/images/categories/unsorted.png"}""");

        var created = await SendAsync(client, "POST", "categories", Sent(made), type);
        Assert.True(created.Status == HttpStatusCode.OK, created.Message);
        var id = await factory.QueryAsync(db => db.Categories.Where(c => c.Name == made).Select(c => c.Id).SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "PUT", $"categories/{id}", Sent(renamed), type)).Status);
        Assert.Equal(renamed, await factory.QueryAsync(db => db.Categories.Where(c => c.Id == id).Select(c => c.Name).SingleAsync()));

        // Cut off on the way: refused, whatever it's called.
        foreach (var (method, path) in new[] { ("POST", "categories"), ("PUT", $"categories/{id}"), ("PUT", "config"), ("POST", "test/iframe") })
        {
            (await SendAsync(client, method, path, Sent(made)[..^1], type)).AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableMessage);
        }

        (await SendAsync(client, "PUT", "config", "{}"u8.ToArray(), type)).AssertError(HttpStatusCode.Conflict, "No data submitted");
        (await SendAsync(client, "PUT", "config", [], type)).AssertError(HttpStatusCode.Conflict, "No data submitted");
    }

    /// <summary>As Organizr's own pages send them, also a big one that arrives in parts.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5000)]
    public async Task A_form_is_still_read_as_a_form(int spaces)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        var name = CompatCalls.Unique("form");
        var form = Encoding.UTF8.GetBytes($"formKey=x&other={new string('a', spaces)}&category={name}&image=plugins%2Fimages%2Fcategories%2Funsorted.png");

        var made = await SendAsync(client, "POST", "categories", form, "application/x-www-form-urlencoded");

        Assert.True(made.Status == HttpStatusCode.OK, made.Message);
        Assert.True(await factory.QueryAsync(db => db.Categories.AnyAsync(c => c.Name == name)));
    }

    /// <summary>However many blanks come first: JSON is still JSON, and a form that can't be read is the client's mistake.</summary>
    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(300_000)]
    public async Task Any_number_of_blanks_may_come_first(int blanks)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        byte[] Sent(string body) => Encoding.UTF8.GetBytes(new string(' ', blanks) + body);
        foreach (var type in new[] { null, "text/plain", "application/x-www-form-urlencoded", "application/json" })
        {
            var name = CompatCalls.Unique("blanks");
            var json = $$"""{"category":"{{name}}","image":"plugins/images/categories/unsorted.png"}""";
            var made = await SendAsync(client, "POST", "categories", Sent(json), type);
            Assert.True(made.Status == HttpStatusCode.OK, $"{type}: {made.Message}");
            Assert.True(await factory.QueryAsync(db => db.Categories.AnyAsync(c => c.Name == name)));
            (await SendAsync(client, "POST", "categories", Sent(json[..^1]), type)).AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableMessage);
            (await SendAsync(client, "POST", "test/iframe", Sent(json[..^1]), type)).AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableMessage);
            foreach (var path in new[] { "categories", "test/iframe" })
            {
                Assert.InRange((int)(await SendAsync(client, "POST", path, Sent(string.Empty), type)).Status, 400, 499);
                Assert.InRange((int)(await SendAsync(client, "POST", path, Sent("category=x"), type)).Status, 400, 499);
            }
        }
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded", 1)]
    [InlineData("multipart/form-data; boundary=x", 0)]
    public async Task A_form_that_cant_be_read_is_a_400(string type, int longName)
    {
        using var client = await Confirmed.ClientAsync(factory, await factory.AddUserAsync(CompatCalls.Unique("admin"), GroupLevels.Admin));
        // A name that's too long, and one cut off on the way.
        var body = longName > 0 ? new string('a', 10_000) + "=1" : "--x\r\nContent-Disposition: form-data; name=\"category\"\r\n\r\ncut";
        foreach (var path in new[] { "categories", "test/iframe" })
        {
            (await SendAsync(client, "POST", path, Encoding.UTF8.GetBytes(body), type)).AssertError(HttpStatusCode.BadRequest, CompatBody.UnreadableFormMessage);
        }
    }

    private Task<(int Settings, int Tabs, int Categories, int Groups, int Users)> StateAsync() => factory.QueryAsync(async db =>
        (await db.Settings.CountAsync(), await db.Tabs.CountAsync(), await db.Categories.CountAsync(), await db.Groups.CountAsync(), await db.Users.CountAsync()));

    private static Task<CompatResult> SendAsync(HttpClient client, string method, string path, byte[] body, string? type = "application/json")
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri("/api/v2/" + path, UriKind.Relative)) { Content = new ByteArrayContent(body) };
        if (type is not null)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }

        return CompatCalls.SendAsync(client, request);
    }
}
