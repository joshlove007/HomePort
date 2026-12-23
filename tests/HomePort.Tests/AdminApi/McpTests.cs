using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using Microsoft.EntityFrameworkCore;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

public sealed class McpTests : IDisposable
{
    private readonly HomePortFactory factory = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task The_server_is_stateless_authenticated_and_lists_only_reads_and_plans()
    {
        var (token, _) = await TokenAsync(AgentScopes.Read);
        using var anonymous = await SendAsync(null, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var listed = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var tools = (await JsonAsync(listed)).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("homeport_get", tools);
        Assert.Contains("homeport_plan", tools);
        Assert.DoesNotContain("homeport_apply", tools);
        Assert.DoesNotContain("homeport_approve", tools);
        using var cross = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", "https://elsewhere.test");
        Assert.True(cross.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest);
        using var get = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", method: HttpMethod.Get);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        using var initialize = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        Assert.Equal("2025-11-25", (await JsonAsync(initialize)).GetProperty("result").GetProperty("protocolVersion").GetString());
        using var discover = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"server/discover"}""");
        var discovery = (await JsonAsync(discover)).GetProperty("result");
        Assert.Equal("complete", discovery.GetProperty("resultType").GetString());
        Assert.Contains(discovery.GetProperty("supportedVersions").EnumerateArray(), version => version.GetString() == "2026-07-28");
    }

    [Fact]
    public async Task Tools_use_scopes_and_plan_creation_and_status_share_the_admin_code()
    {
        var (read, _) = await TokenAsync(AgentScopes.Read);
        var (planner, tokenId) = await TokenAsync(AgentScopes.ConfigPlan);
        var tab = new Tab { Name = Unique("mcp-tab"), Url = "https://example.test/", Image = "x.png", Enabled = true, GroupId = GroupLevels.User };
        await factory.UpdateAsync(async db => { db.Tabs.Add(tab); await db.SaveChangesAsync(Ct); });
        using var denied = await SendAsync(read, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"homeport_plan","arguments":{"steps":[]}}}""");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var listed = await SendAsync(read, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"homeport_get","arguments":{"path":"tabs"}}}""");
        Assert.Contains((await JsonAsync(listed)).GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("items").EnumerateArray(), i => i.GetProperty("name").GetString() == tab.Name);
        using var missing = await SendAsync(planner, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"homeport_plan"}}""");
        Assert.True((await JsonAsync(missing)).GetProperty("result").GetProperty("isError").GetBoolean());
        using var plan = await SendAsync(planner, JsonSerializer.Serialize(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = 4, ["method"] = "tools/call", ["params"] = new { name = "homeport_plan", arguments = new { steps = new[] { new { op = "tab.update", id = tab.Id, body = new { ping = true } } } } } }));
        var made = (await JsonAsync(plan)).GetProperty("result").GetProperty("structuredContent").GetProperty("data");
        var id = made.GetProperty("id").GetString()!;
        Assert.Equal("pending", made.GetProperty("status").GetString());
        Assert.Contains(id, (await JsonAsync(plan)).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        using var status = await SendAsync(planner, JsonSerializer.Serialize(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = 5, ["method"] = "tools/call", ["params"] = new { name = "homeport_plan_status", arguments = new { id } } }));
        Assert.Equal(id, (await JsonAsync(status)).GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("id").GetString());
        Assert.Equal($"mcp:{tokenId}", await factory.QueryAsync(db => db.AgentPlans.Where(p => p.Id == id).Select(p => p.CreatedVia).SingleAsync(Ct)));
    }

    private async Task<(string Token, int Id)> TokenAsync(params string[] scopes)
    {
        var owner = await factory.AddUserAsync(Unique("mcp-admin"), GroupLevels.Admin);
        return await AdminApiTests.TokenAsync(factory, owner, ApiToken.KindAgent, scopes);
    }

    private async Task<HttpResponseMessage> SendAsync(string? token, string body, string? origin = null, HttpMethod? method = null)
    {
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, new Uri("/mcp", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
}
