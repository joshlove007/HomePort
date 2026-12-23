using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;

namespace HomePort.Tests.AdminApi;

public sealed class PortalModeApiTests
{
    private const string Path = "/api/admin/v1/portal/mode";
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_and_changes_mode_with_etag_audit_and_high_risk()
    {
        using var factory = new HomePortFactory();
        var owner = await factory.AddUserAsync("portal-api-admin", GroupLevels.Admin);
        var token = await TokenAsync(factory, owner, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        using var client = factory.AnonymousClient();
        using var first = await SendAsync(client, HttpMethod.Get, token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("full", JsonElement.Parse(await first.Content.ReadAsStringAsync(Cancel)).GetProperty("mode").GetString());
        var etag = first.Headers.ETag!.ToString();
        using var stale = await SendAsync(client, HttpMethod.Put, token, """{"mode":"front-door"}""", "\"stale\"", "portal-mode-retry");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var changed = await SendAsync(client, HttpMethod.Put, token, """{"mode":"front-door"}""", etag, "portal-mode-retry");
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("front-door", JsonElement.Parse(await changed.Content.ReadAsStringAsync(Cancel)).GetProperty("mode").GetString());
        Assert.NotEqual(etag, changed.Headers.ETag!.ToString());
        using var again = await SendAsync(client, HttpMethod.Get, token);
        Assert.Equal("front-door", JsonElement.Parse(await again.Content.ReadAsStringAsync(Cancel)).GetProperty("mode").GetString());
        var audit = await factory.AuditAsync("config.update");
        Assert.Single(audit, entry => entry.Detail == "Portal mode: full -> front-door");
        using var same = await SendAsync(client, HttpMethod.Put, token, """{"mode":"front-door"}""", changed.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Single(await factory.AuditAsync("config.update"), entry => entry.Detail == "Portal mode: full -> front-door");
        using var replay = await SendAsync(client, HttpMethod.Put, token, """{"mode":"front-door"}""", etag, "portal-mode-retry");
        Assert.Equal(HttpStatusCode.PreconditionFailed, replay.StatusCode);
    }

    [Fact]
    public async Task Rejects_invalid_modes_and_tokens_without_high_risk()
    {
        using var factory = new HomePortFactory();
        var owner = await factory.AddUserAsync("portal-api-risk", GroupLevels.Admin);
        var normal = await TokenAsync(factory, owner, AgentScopes.Read, AgentScopes.ConfigApply);
        var high = await TokenAsync(factory, owner, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        using var client = factory.AnonymousClient();
        using var refused = await SendAsync(client, HttpMethod.Put, normal, """{"mode":"front-door"}""");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var invalid = await SendAsync(client, HttpMethod.Put, high, """{"mode":"other"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var missing = await SendAsync(client, HttpMethod.Put, high, "{}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
    }

    [Fact]
    public async Task Owner_limited_tokens_cannot_change_a_global_setting()
    {
        using var factory = new HomePortFactory();
        var owner = await factory.AddUserAsync("portal-api-owner", GroupLevels.Admin);
        var token = await TokenAsync(factory, owner, [AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh], "rigging");
        using var client = factory.AnonymousClient();
        using var response = await SendAsync(client, HttpMethod.Put, token, """{"mode":"front-door"}""");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static Task<string> TokenAsync(HomePortFactory factory, User owner, params string[] scopes) =>
        TokenAsync(factory, owner, scopes, null);

    private static async Task<string> TokenAsync(HomePortFactory factory, User owner, string[] scopes, string? ownerScope)
    {
        var token = ApiTokenRules.Generate();
        await factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { Name = "portal-mode", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id, OwnerScope = ownerScope, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Cancel);
        });
        return token;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string token, string? body = null, string? etag = null, string? key = null)
    {
        var request = AdminApiTests.Request(method, Path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        }
        if (key is not null)
        {
            request.Headers.Add(Idempotency.Header, key);
        }
        return client.SendAsync(request, Cancel);
    }
}
