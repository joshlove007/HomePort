using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        using var unsupported = await SendAsync(token, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", version: "2099-01-01");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(-32022, (await JsonAsync(unsupported)).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("tabs", McpTools.Area("tabs?unique-query"));
        Assert.Equal("unknown", McpTools.Area("arbitrary?unique-query"));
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
        using var single = await SendAsync(read, JsonSerializer.Serialize(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "tools/call", ["params"] = new { name = "homeport_get", arguments = new { path = "tabs/" + tab.Id } } }));
        Assert.False(string.IsNullOrEmpty((await JsonAsync(single)).GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("etag").GetString()));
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
        await factory.Services.GetRequiredService<AdminApiReads>().FlushAsync(Ct);
        Assert.True(await factory.QueryAsync(db => db.AuditLog.AnyAsync(a => a.Via != null && a.Via.StartsWith("mcp:") && a.Action == "api.reads", Ct)));
    }

    [Fact]
    public async Task A_reused_client_ref_only_replays_the_same_steps()
    {
        var (token, _) = await TokenAsync(AgentScopes.ConfigPlan);
        var tab = new Tab { Name = Unique("mcp-retry"), Url = "https://example.test/", Image = "x.png", Enabled = true, GroupId = GroupLevels.User };
        await factory.UpdateAsync(async db => { db.Tabs.Add(tab); await db.SaveChangesAsync(Ct); });
        string Request(bool ping) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new
            {
                name = "homeport_plan",
                arguments = new
                {
                    clientRef = "same",
                    steps = new[] { new { op = "tab.update", id = tab.Id, body = new { ping } } },
                },
            },
        });
        using var first = await SendAsync(token, Request(true));
        var id = (await JsonAsync(first)).GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("id").GetString();
        using var replay = await SendAsync(token, Request(true));
        Assert.Equal(id, (await JsonAsync(replay)).GetProperty("result").GetProperty("structuredContent").GetProperty("data").GetProperty("id").GetString());
        using var conflict = await SendAsync(token, Request(false));
        Assert.True((await JsonAsync(conflict)).GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains(id!, (await JsonAsync(conflict)).GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Modern_requests_validate_mirrored_headers_before_dispatch_and_legacy_requests_still_work()
    {
        var (token, _) = await TokenAsync(AgentScopes.Read);
        const string tool = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"homeport_get","arguments":{"path":"tabs"}}}""";
        using var missing = await SendAsync(token, tool, mirror: false);
        using var wrong = await SendAsync(token, tool, mirroredMethod: "ping");
        using var wrongName = await SendAsync(token, tool, mirroredName: "homeport_plan");
        using var encoded = await SendAsync(token, tool, mirroredName: "=?base64?aG9tZXBvcnRfZ2V0?=");
        using var legacy = await SendAsync(token, tool, version: "2025-11-25", mirror: false);
        using var badEncoding = await SendAsync(token, tool, mirroredName: "=?base64?%%%?=");

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(-32020, (await JsonAsync(missing)).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongName.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badEncoding.StatusCode);
        Assert.Equal(HttpStatusCode.OK, encoded.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
    }

    private async Task<(string Token, int Id)> TokenAsync(params string[] scopes)
    {
        var owner = await factory.AddUserAsync(Unique("mcp-admin"), GroupLevels.Admin);
        return await AdminApiTests.TokenAsync(factory, owner, ApiToken.KindAgent, scopes);
    }

    private async Task<HttpResponseMessage> SendAsync(string? token, string body, string? origin = null, HttpMethod? method = null, string? version = "2026-07-28",
        bool mirror = true, string? mirroredMethod = null, string? mirroredName = null)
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

        if (version is not null)
        {
            request.Headers.Add("MCP-Protocol-Version", version);
        }

        if (mirror)
        {
            using var json = JsonDocument.Parse(body);
            var rpcMethod = json.RootElement.GetProperty("method").GetString()!;
            request.Headers.Add("Mcp-Method", mirroredMethod ?? rpcMethod);
            if (json.RootElement.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object)
            {
                var field = rpcMethod switch { "tools/call" or "prompts/get" => "name", "resources/read" => "uri", _ => null };
                if (field is not null && parameters.TryGetProperty(field, out var name) && name.ValueKind == JsonValueKind.String)
                {
                    request.Headers.Add("Mcp-Name", mirroredName ?? name.GetString()!);
                }
            }
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
}
