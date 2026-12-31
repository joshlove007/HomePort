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

/// <summary>People and groups through <c>/api/admin/v1</c>: the Users and Groups pages' own code, behind the users scope and High risk.</summary>
public sealed class PeopleApiTests : IClassFixture<HomePortFactory>
{
    private const string Base = "/api/admin/v1";

    private readonly HomePortFactory _factory;

    public PeopleApiTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("read", "GET", "/users")]
    [InlineData("read", "POST", "/groups")]
    [InlineData("config:apply", "GET", "/users/1")]
    [InlineData("config:apply", "DELETE", "/users/1/sessions")]
    public async Task People_need_the_users_scope(string scope, string method, string path)
    {
        var (token, _) = await TokenAsync(scope);

        using var response = await SendAsync(new HttpMethod(method), path, token, method is "GET" or "DELETE" ? null : "{}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("auth.scope", await CodeAsync(response));
    }

    [Fact]
    public async Task A_users_token_adds_changes_and_signs_out_people_through_the_users_pages_code()
    {
        var (token, tokenId) = await TokenAsync(AgentScopes.Users);
        var (high, highId) = await RawTokenAsync(AgentScopes.Users, AgentScopes.AdminHigh);
        var name = Unique("api-person");

        // A new name and address are who the apps and the directory take the person to be, so adding one is High risk.
        using var notCreated = await SendAsync(HttpMethod.Post, "/users", token, $$"""{ "username": "{{name}}", "password": "Synthetic-pass-1" }""");
        Assert.Equal("auth.high-risk", await CodeAsync(notCreated));
        using var created = await SendAsync(HttpMethod.Post, "/users", high,
            $$"""{ "username": "{{name}}", "password": "Synthetic-pass-1", "email": "{{name}}@example.test", "group": "Power User" }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var id = view.GetProperty("id").GetInt32();
        Assert.Equal(GroupLevels.PowerUser, view.GetProperty("group").GetInt32());
        Assert.True(view.GetProperty("hasPassword").GetBoolean());
        Assert.False(view.TryGetProperty("password", out _));

        using var byName = await SendAsync(HttpMethod.Get, $"/users/by-name/{name.ToUpperInvariant()}", token);
        Assert.Equal(id, JsonElement.Parse(await byName.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32());
        var etag = byName.Headers.ETag!.Tag;

        using var stale = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "displayName": "Ann" }""", ifMatch: "\"stale\"");
        using var patched = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "displayName": "Ann", "locked": true }""", ifMatch: etag);
        using var badGroup = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "group": "Nobody" }""");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var after = JsonElement.Parse(await patched.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("Ann", after.GetProperty("displayName").GetString());
        Assert.True(after.GetProperty("locked").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badGroup.StatusCode);

        // Password reset links go to other addresses too, so changing them is High risk; sending them back as they are isn't.
        using var notAdded = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "otherEmails": ["ann.home@example.test"] }""");
        using var added = await SendAsync(HttpMethod.Patch, $"/users/{id}", high, """{ "otherEmails": ["ann.home@example.test"] }""");
        using var sentBack = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "otherEmails": ["ANN.home@example.test"] }""");
        Assert.Equal("auth.high-risk", await CodeAsync(notAdded));
        Assert.Equal(["ann.home@example.test"], JsonElement.Parse(await added.Content.ReadAsStringAsync(Cancel)).GetProperty("otherEmails").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(HttpStatusCode.OK, sentBack.StatusCode);

        // Letting the locked account in again is High risk for a token.
        using var unlock = await SendAsync(HttpMethod.Patch, $"/users/{id}", token, """{ "locked": false }""");
        Assert.Equal("auth.high-risk", await CodeAsync(unlock));

        // Deleting frees the name and address for someone else to claim, so it's High risk too.
        using var signedOut = await SendAsync(HttpMethod.Delete, $"/users/{id}/sessions", token);
        using var notDeleted = await SendAsync(HttpMethod.Delete, $"/users/{id}", token);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/users/{id}", high);
        Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(notDeleted));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var audit = await _factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => (a.Via == $"api:{tokenId}" || a.Via == $"api:{highId}") && a.Action != "api.refused").OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel));
        Assert.Equal(["user.create", "user.update", "user.update", "user.update", "user.signout-all", "user.delete"], audit);
    }

    [Fact]
    public async Task Admins_passwords_and_two_factor_are_high_risk_for_a_token()
    {
        var (token, _) = await TokenAsync(AgentScopes.Users);
        var (high, _) = await RawTokenAsync(AgentScopes.Users, AgentScopes.AdminHigh);
        var admin = await _factory.AddUserAsync(Unique("api-admin"), GroupLevels.Admin);
        var person = await _factory.AddUserAsync(Unique("api-plain"), GroupLevels.User);

        using var makeAdmin = await SendAsync(HttpMethod.Post, "/users", token, $$"""{ "username": "{{Unique("api-new")}}", "password": "Synthetic-pass-1", "group": 1 }""");
        using var promote = await SendAsync(HttpMethod.Patch, $"/users/{person.Id}", token, """{ "group": "Admin" }""");
        using var touchAdmin = await SendAsync(HttpMethod.Patch, $"/users/{admin.Id}", token, """{ "displayName": "Boss" }""");
        using var password = await SendAsync(HttpMethod.Put, $"/users/{person.Id}/password", token, """{ "password": "Synthetic-pass-2" }""");
        using var twoFactor = await SendAsync(HttpMethod.Post, $"/users/{person.Id}/reset-2fa", token);
        using var signOutAdmin = await SendAsync(HttpMethod.Delete, $"/users/{admin.Id}/sessions", token);
        using var email = await SendAsync(HttpMethod.Patch, $"/users/{person.Id}", token, """{ "email": "someone.else@example.test" }""");
        using var rename = await SendAsync(HttpMethod.Patch, $"/users/{person.Id}", token, $$"""{ "username": "{{Unique("api-taken-over")}}" }""");
        Assert.All([makeAdmin, promote, touchAdmin, password, twoFactor, signOutAdmin, email, rename], response => Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode));
        Assert.Equal("auth.high-risk", await CodeAsync(promote));
        Assert.Equal("auth.high-risk", await CodeAsync(password));

        using var withHigh = await SendAsync(HttpMethod.Put, $"/users/{person.Id}/password", high, """{ "password": "Synthetic-pass-2" }""");
        using var promoted = await SendAsync(HttpMethod.Patch, $"/users/{person.Id}", high, """{ "group": "Co-Admin" }""");
        Assert.Equal(HttpStatusCode.NoContent, withHigh.StatusCode);
        Assert.Equal(HttpStatusCode.OK, promoted.StatusCode);
        Assert.Equal(GroupLevels.CoAdmin, await _factory.QueryAsync(db => db.Users.Where(u => u.Id == person.Id).Select(u => u.GroupId).SingleAsync(Cancel)));

        // Whatever its scopes, never an Admin's or Co-Admin's, nor its own owner's.
        var owner = await _factory.QueryAsync(db => db.ApiTokens.OrderByDescending(t => t.Id).Select(t => t.UserId).FirstAsync(Cancel));
        foreach (var id in new[] { person.Id, admin.Id, owner })
        {
            using var set = await SendAsync(HttpMethod.Put, $"/users/{id}/password", high, """{ "password": "Synthetic-pass-3" }""");
            using var reset = await SendAsync(HttpMethod.Post, $"/users/{id}/reset-2fa", high);
            Assert.Equal((HttpStatusCode.Forbidden, "auth.not-for-tokens"), (set.StatusCode, await CodeAsync(set)));
            Assert.Equal((HttpStatusCode.Forbidden, "auth.not-for-tokens"), (reset.StatusCode, await CodeAsync(reset)));
        }
    }

    [Fact]
    public async Task A_token_never_makes_identifiers_trusted_and_creates_accounts_locked_when_asked()
    {
        var (token, _) = await RawTokenAsync(AgentScopes.Users, AgentScopes.AdminHigh);
        var person = await _factory.AddUserAsync(Unique("api-trust"), GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == person.Id, Cancel)).IdentifiersTrusted = true;
            await db.SaveChangesAsync(Cancel);
        });

        using var renamed = await SendAsync(HttpMethod.Patch, $"/users/{person.Id}", token, $$"""{ "username": "{{Unique("api-renamed")}}" }""");
        using var created = await SendAsync(HttpMethod.Post, "/users", token,
            $$"""{ "username": "{{Unique("api-locked")}}", "password": "Synthetic-pass-1", "locked": true, "disabled": true }""");

        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.False(await _factory.QueryAsync(db => db.Users.Where(u => u.Id == person.Id).Select(u => u.IdentifiersTrusted).SingleAsync(Cancel)));
        var view = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel));
        Assert.True(view.GetProperty("locked").GetBoolean());
        Assert.True(view.GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public async Task Groups_are_added_changed_and_deleted_with_the_groups_pages_rules()
    {
        var (token, tokenId) = await TokenAsync(AgentScopes.Users);
        var (high, highId) = await RawTokenAsync(AgentScopes.Users, AgentScopes.AdminHigh);
        var name = Unique("Family");

        // Forward auth tells the apps a person's group by its name, so adding or renaming a group is High risk.
        using var notCreated = await SendAsync(HttpMethod.Post, "/groups", token, $$"""{ "name": "{{name}}", "image": "plugins/images/groups/family.png" }""");
        using var noImage = await SendAsync(HttpMethod.Post, "/groups", high, $$"""{ "name": "{{name}}" }""");
        using var created = await SendAsync(HttpMethod.Post, "/groups", high, $$"""{ "name": "{{name}}", "image": "plugins/images/groups/family.png" }""");
        Assert.Equal("auth.high-risk", await CodeAsync(notCreated));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noImage.StatusCode);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32();
        Assert.True(id > GroupLevels.User);

        using var notRenamed = await SendAsync(HttpMethod.Patch, $"/groups/{GroupLevels.User}", token, """{ "name": "Admins" }""");
        using var reimaged = await SendAsync(HttpMethod.Patch, $"/groups/{id}", token, """{ "image": "plugins/images/groups/user.png" }""", ifMatch: created.Headers.ETag!.Tag);
        // A group may be called what the gate calls its "anyone signed in" threshold; by name, people get the group.
        using var renamed = await SendAsync(HttpMethod.Patch, $"/groups/{id}", high, """{ "name": "Anyone signed in" }""");
        var member = await _factory.AddUserAsync(Unique("api-member"), GroupLevels.User);
        using var joined = await SendAsync(HttpMethod.Patch, $"/users/{member.Id}", token, """{ "group": "anyone signed in" }""");
        Assert.Equal(id, JsonElement.Parse(await joined.Content.ReadAsStringAsync(Cancel)).GetProperty("group").GetInt32());
        using var left = await SendAsync(HttpMethod.Patch, $"/users/{member.Id}", token, """{ "group": "User" }""");
        Assert.Equal(HttpStatusCode.OK, left.StatusCode);
        using var coAdminDefault = await SendAsync(HttpMethod.Patch, $"/groups/{GroupLevels.CoAdmin}", token, """{ "default": true }""");
        using var builtIn = await SendAsync(HttpMethod.Delete, $"/groups/{GroupLevels.User}", token);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/groups/{id}", token);
        Assert.Equal("auth.high-risk", await CodeAsync(notRenamed));
        Assert.Equal(HttpStatusCode.OK, reimaged.StatusCode);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(coAdminDefault));
        Assert.Equal(HttpStatusCode.Conflict, builtIn.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var audit = await _factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => (a.Via == $"api:{tokenId}" || a.Via == $"api:{highId}") && a.Action != "api.refused").OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel));
        Assert.Equal(["group.create", "group.update", "group.update", "user.update", "user.update", "group.delete"], audit);
    }

    private async Task<(string Token, int Id)> TokenAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("people-admin"), GroupLevels.Admin);
        return await AdminApiTests.TokenAsync(_factory, owner, ApiToken.KindAgent, scopes);
    }

    /// <summary>A token with <c>admin:high</c>, which is only ever made with a two-factor code, so it's written straight to the database.</summary>
    private async Task<(string Token, int Id)> RawTokenAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("people-admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "high", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, string? body = null, string? ifMatch = null)
    {
        using var client = _factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, Base + path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(ifMatch));
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString();
}
