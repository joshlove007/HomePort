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

    private Task<(int Settings, int Tabs, int Categories, int Groups, int Users)> StateAsync() => factory.QueryAsync(async db =>
        (await db.Settings.CountAsync(), await db.Tabs.CountAsync(), await db.Categories.CountAsync(), await db.Groups.CountAsync(), await db.Users.CountAsync()));

    private static Task<CompatResult> SendAsync(HttpClient client, string method, string path, byte[] body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri("/api/v2/" + path, UriKind.Relative)) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        return CompatCalls.SendAsync(client, request);
    }
}
