using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>Who may call /api/admin/v1 and /openapi/v1.json, and what a token can never do.</summary>
public sealed partial class AdminApiTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminApiTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] ReadOnly = [AgentScopes.Read];

    internal static async Task<(string Token, int Id)> TokenAsync(HomePortFactory factory, User owner, string kind, params string[] scopes)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null));
        var (created, error) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(Unique("script"), 7, scopes)
        {
            Kind = kind,
            AgentName = kind == ApiToken.KindAgent ? "Test agent on ci" : null,
        }, Cancel);
        Assert.Null(error);
        return (created!.Token, created.Id);
    }

    private async Task<(string Token, int Id, User Owner)> AgentAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var (token, id) = await TokenAsync(_factory, owner, ApiToken.KindAgent, scopes);
        return (token, id, owner);
    }

    /// <summary>
    /// A request from <paramref name="address"/>, by default a random one, so the refused tokens some tests send never
    /// add up to the per-address limit for the others.
    /// </summary>
    internal static HttpRequestMessage Request(HttpMethod method, string path, string? token, string? address = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.Add(HomePortFactory.RemoteAddressHeader, address ?? "203.0.113." + Random.Shared.Next(1, 255).ToString(CultureInfo.InvariantCulture));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, HttpClient? client = null)
    {
        using var owned = client is null ? _factory.AnonymousClient() : null;
        return await (client ?? owned!).SendAsync(Request(method, path, token), Cancel);
    }

    internal static async Task<JsonElement> ProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.Equal((int)response.StatusCode, problem.GetProperty("status").GetInt32());
        Assert.StartsWith(AdminProblem.TypeBase, problem.GetProperty("type").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("code").GetString()));
        return problem;
    }

    [Theory]
    [InlineData("read", "GET", "/api/admin/v1/overview", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/api/admin/v1/diagnostics", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/api/admin/v1/tokens", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/openapi/v1.json", HttpStatusCode.OK)]
    [InlineData("config:apply", "GET", "/api/admin/v1/overview", HttpStatusCode.Forbidden)]
    [InlineData("config:apply", "GET", "/api/admin/v1/tokens", HttpStatusCode.Forbidden)]
    [InlineData("config:apply", "GET", "/openapi/v1.json", HttpStatusCode.Forbidden)]
    [InlineData("users", "GET", "/api/admin/v1/diagnostics", HttpStatusCode.Forbidden)]
    [InlineData("audit:read", "GET", "/api/admin/v1/overview", HttpStatusCode.Forbidden)]
    [InlineData("admin:high", "GET", "/api/admin/v1/overview", HttpStatusCode.Forbidden)]
    public async Task A_token_acts_only_within_its_scopes(string scope, string method, string path, HttpStatusCode expected)
    {
        // admin:high is only ever made with a two-factor code, so this one is written straight to the database.
        var (token, _, _) = scope == AgentScopes.AdminHigh ? await RawTokenAsync(scope) : await AgentAsync(scope);

        using var response = await SendAsync(new HttpMethod(method), path, token);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Equal("auth.scope", (await ProblemAsync(response)).GetProperty("code").GetString());
        }
    }

    private async Task<(string Token, int Id, User Owner)> RawTokenAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "raw", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id, owner);
    }

    [Fact]
    public async Task Organizr_scopes_the_token_header_and_apikey_never_reach_the_admin_api()
    {
        var owner = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var (v2Admin, _) = await TokenAsync(_factory, owner, ApiToken.KindScript, ApiTokenScopes.Admin, ApiTokenScopes.ConfigRead);
        var (reader, _) = await TokenAsync(_factory, owner, ApiToken.KindScript, AgentScopes.Read);

        // The v2 "admin" scope is everything on /api/v2 and nothing here.
        using (var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", v2Admin))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        // Only Authorization: Bearer counts; the Organizr-style Token header and ?apikey= don't.
        using var client = _factory.AnonymousClient();
        using var tokenHeader = Request(HttpMethod.Get, "/api/admin/v1/overview", null);
        tokenHeader.Headers.Add("Token", reader);
        using (var response = await client.SendAsync(tokenHeader, Cancel))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using (var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview?apikey=" + reader, null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // An agent token is nothing on /api/v2.
        var (agent, _, _) = await AgentAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        using (var response = await SendAsync(HttpMethod.Get, "/api/v2/config", agent))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task A_bearer_token_is_judged_alone_even_with_an_admin_session_cookie()
    {
        var admin = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        using var signedIn = await _factory.SignedInClientAsync(admin);
        var (narrow, _, _) = await AgentAsync(AgentScopes.ConfigPlan);

        using (var withSession = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", null, signedIn))
        {
            Assert.Equal(HttpStatusCode.OK, withSession.StatusCode);
        }

        using var withBoth = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", narrow, signedIn);
        Assert.Equal(HttpStatusCode.Forbidden, withBoth.StatusCode);

        using var wrongBearer = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", "hp_" + new string('x', 43), signedIn);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongBearer.StatusCode);

        // Choosing Bearer without a token is refused too, never answered with the session.
        foreach (var header in new[] { "Bearer", "bearer   " })
        {
            using var empty = Request(HttpMethod.Get, "/api/admin/v1/overview", null);
            empty.Headers.TryAddWithoutValidation("Authorization", header);
            using var response = await signedIn.SendAsync(empty, Cancel);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("auth.token-refused", (await ProblemAsync(response)).GetProperty("code").GetString());
        }
    }

    [Theory]
    [InlineData("revoked", "auth.token-revoked")]
    [InlineData("expired", "auth.token-expired")]
    [InlineData("revoked and expired", "auth.token-revoked")]
    [InlineData("expired, disabled admin", "auth.token-expired")]
    [InlineData("disabled admin", "auth.token-refused")]
    [InlineData("other network", "auth.token-refused")]
    [InlineData("cleared", "auth.token-refused")]
    [InlineData("revoked, throttled address", "auth.token-refused")]
    public async Task A_refused_token_says_whether_it_was_revoked_or_expired(string how, string code)
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.Read);
        await _factory.UpdateAsync(async db =>
        {
            var row = await db.ApiTokens.SingleAsync(t => t.Id == id, Cancel);
            row.Revoked = how.StartsWith("revoked", StringComparison.Ordinal) ? DateTime.UtcNow : null;
            row.Expires = how.Contains("expired", StringComparison.Ordinal) ? DateTime.UtcNow.AddMinutes(-1) : row.Expires;
            row.AllowedNetworks = how == "other network" ? "192.0.2.0/24" : null;
            (await db.Users.SingleAsync(u => u.Id == owner.Id, Cancel)).Disabled = how.Contains("disabled", StringComparison.Ordinal);
            if (how == "cleared")
            {
                db.ApiTokens.Remove(row);
            }

            await db.SaveChangesAsync(Cancel);
        });
        using var client = _factory.AnonymousClient();
        var address = $"198.19.{id % 250}.7";
        if (how.EndsWith("throttled address", StringComparison.Ordinal))
        {
            for (var i = 0; i < ApiTokenAuth.FailureLimit; i++)
            {
                using var wrong = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", "hp_" + new string('x', 43), address), Cancel);
            }
        }

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", token, address), Cancel);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(code, (await ProblemAsync(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(GroupLevels.Admin, "/api/admin/v1/diagnostics", HttpStatusCode.OK)]
    [InlineData(GroupLevels.CoAdmin, "/api/admin/v1/overview", HttpStatusCode.OK)]
    [InlineData(GroupLevels.CoAdmin, "/openapi/v1.json", HttpStatusCode.OK)]
    [InlineData(GroupLevels.CoAdmin, "/api/admin/v1/diagnostics", HttpStatusCode.Forbidden)]
    [InlineData(GroupLevels.CoAdmin, "/api/admin/v1/tokens", HttpStatusCode.Forbidden)]
    [InlineData(GroupLevels.User, "/api/admin/v1/overview", HttpStatusCode.Forbidden)]
    [InlineData(GroupLevels.User, "/openapi/v1.json", HttpStatusCode.Forbidden)]
    public async Task Sessions_need_their_level(int group, string path, HttpStatusCode expected)
    {
        var user = await _factory.AddUserAsync(Unique("person"), group);
        using var client = await _factory.SignedInClientAsync(user);

        using var response = await SendAsync(HttpMethod.Get, path, null, client);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Without_credentials_the_answer_is_a_problem_that_never_echoes_what_was_sent()
    {
        using (var anonymous = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("auth.required", (await ProblemAsync(anonymous)).GetProperty("code").GetString());
            Assert.Equal("Bearer", anonymous.Headers.WwwAuthenticate.ToString());
        }

        const string Sent = "hp_CANARYcanaryCANARYcanaryCANARYcanaryCANARY";
        using var refused = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", Sent);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        var problem = await ProblemAsync(refused);
        Assert.Equal("auth.token-refused", problem.GetProperty("code").GetString());
        Assert.DoesNotContain("CANARY", problem.ToString(), StringComparison.Ordinal);

        foreach (var path in new[] { "/api/admin/v1/no-such-thing", "/api/admin/v1/x.json", "/api/admin/v1/gate/apps.json", "/api/admin/v1/tabs/1/x.txt" })
        {
            using var missing = await SendAsync(HttpMethod.Get, path, null);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("not-found", (await ProblemAsync(missing)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Unreadable_requests_get_problem_details()
    {
        var (token, _, _) = await AgentAsync(AgentScopes.Read);
        using var client = _factory.AnonymousClient();

        using var malformed = Request(HttpMethod.Post, "/api/admin/v1/setup", null);
        malformed.Content = new StringContent("{\"admin\": ", System.Text.Encoding.UTF8, "application/json");
        using (var response = await client.SendAsync(malformed, Cancel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("request.invalid", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        foreach (var type in new[] { "text/plain", null })
        {
            using var wrongType = Request(HttpMethod.Post, "/api/admin/v1/setup", null);
            wrongType.Content = new ByteArrayContent("{}"u8.ToArray());
            if (type is not null)
            {
                wrongType.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
            }

            using var response = await client.SendAsync(wrongType, Cancel);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
            Assert.Equal("request.media-type", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        // A chunked body with no Content-Type has no length to go by either (JsonContent doesn't compute one).
        using var chunked = Request(HttpMethod.Post, "/api/admin/v1/setup", null);
        chunked.Content = JsonContent.Create(new { });
        chunked.Content.Headers.ContentType = null;
        using (var response = await client.SendAsync(chunked, Cancel))
        {
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
            Assert.Equal("request.media-type", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        using (var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/tokens?limit=lots", token))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await ProblemAsync(response);
            Assert.Equal("request.invalid", problem.GetProperty("code").GetString());
            Assert.DoesNotContain("lots", problem.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Scope_refusals_count_against_the_tokens_rate_limit()
    {
        var (token, _, _) = await AgentAsync(AgentScopes.Read);
        using var client = _factory.AnonymousClient();

        HttpStatusCode last = default;
        for (var i = 0; i <= AdminApiRateLimits.WritesPerMinute; i++)
        {
            using var request = Request(HttpMethod.Post, "/api/admin/v1/tabs", token);
            request.Content = JsonContent.Create(new { name = "x" });
            using var response = await client.SendAsync(request, Cancel);
            last = response.StatusCode;
            Assert.True(last is HttpStatusCode.Forbidden || i == AdminApiRateLimits.WritesPerMinute, $"call {i} got {last}");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    /// <summary>Fails the bearer checks' database queries while <see cref="Failing"/> is set.</summary>
    private sealed class FailingTokenQueries : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Failing { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default) =>
            Failing && command.CommandText.Contains("\"ApiTokens\"", StringComparison.Ordinal)
                ? throw new InvalidOperationException("The database is gone")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    [Fact]
    public async Task Failures_before_the_endpoint_still_answer_problem_details()
    {
        var queries = new FailingTokenQueries();
        using var factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(queries));
                // As in production: a request that can't be bound is an empty 400 or 415, not an exception.
                services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
            },
        };
        using var client = factory.AnonymousClient();

        using var malformed = Request(HttpMethod.Post, "/api/admin/v1/setup", null);
        malformed.Content = new StringContent("{\"admin\": ", System.Text.Encoding.UTF8, "application/json");
        using (var response = await client.SendAsync(malformed, Cancel))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("request.invalid", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        foreach (var type in new[] { "text/plain", null })
        {
            using var wrongType = Request(HttpMethod.Post, "/api/admin/v1/setup", null);
            wrongType.Content = new ByteArrayContent("{}"u8.ToArray());
            if (type is not null)
            {
                wrongType.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
            }

            using var response = await client.SendAsync(wrongType, Cancel);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
            Assert.Equal("request.media-type", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        // The bearer check runs before any endpoint: when the database fails there, the answer is still a problem.
        queries.Failing = true;
        using (var response = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", "hp_" + new string('x', 43)), Cancel))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var problem = await ProblemAsync(response);
            Assert.Equal("server-error", problem.GetProperty("code").GetString());
            Assert.DoesNotContain("gone", problem.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_token_can_never_make_a_token()
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.Users, AgentScopes.SecretsWrite);
        var before = await _factory.QueryAsync(db => db.ApiTokens.CountAsync(Cancel));

        // There's no route for it...
        using var client = _factory.AnonymousClient();
        using var post = Request(HttpMethod.Post, "/api/admin/v1/tokens", token);
        post.Content = JsonContent.Create(new { name = "more", days = 30, scopes = ReadOnly });
        using var response = await client.SendAsync(post, Cancel);
        Assert.False(response.IsSuccessStatusCode);

        // ...and the one place tokens are made refuses any call that came with a token, whatever its scopes.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var call = new AdminCall(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null) { IsScopedToken = true },
                AdminVia.Token(id, "agent"), new HashSet<string>(AgentScopes.Names, StringComparer.Ordinal));
            var (created, error) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest("more", 1, [AgentScopes.Read]), Cancel);
            Assert.Null(created);
            Assert.Equal("token.by-token", error?.Code);

            // Not even disguised as a page call: a caller marked as a token is never an Admin here.
            var disguised = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null) { IsScopedToken = true });
            Assert.Equal(StatusCodes.Status403Forbidden, (await ApiTokensAdmin.CreateAsync(disguised, new ApiTokensAdmin.TokenRequest("more", 1, [AgentScopes.Read]), Cancel)).Error?.Status);
        }

        Assert.Equal(before, await _factory.QueryAsync(db => db.ApiTokens.CountAsync(Cancel)));
    }

    [Fact]
    public async Task A_token_revokes_only_itself_and_the_audit_names_the_token()
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.Read);
        var (other, otherId) = await TokenAsync(_factory, owner, ApiToken.KindAgent, AgentScopes.ConfigPlan);

        using (var response = await SendAsync(HttpMethod.Delete, $"/api/admin/v1/tokens/{otherId}", token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("token.revoke-forbidden", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        // Refused by the change itself, not by a scope: audited all the same, after the rollback.
        var tried = (await _factory.AuditAsync("api.refused")).Single(a => a.Via == $"api:{id}");
        Assert.Contains("/api/admin/v1/tokens/{id", tried.Detail, StringComparison.Ordinal);

        // A token without read may still revoke itself.
        using (var response = await SendAsync(HttpMethod.Delete, $"/api/admin/v1/tokens/{otherId}", other))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        using (var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", other))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var revoke = (await _factory.AuditAsync("apitoken.revoke")).Single(a => a.Detail!.StartsWith($"API token {otherId} ", StringComparison.Ordinal));
        Assert.Equal(($"api:{otherId}", (int?)owner.Id), (revoke.Via, revoke.UserId));

        // Clearing ended tokens is for people.
        using var clear = await SendAsync(HttpMethod.Delete, "/api/admin/v1/tokens?ended=true", token);
        Assert.Equal(HttpStatusCode.Forbidden, clear.StatusCode);
    }

    [Fact]
    public async Task A_scope_refusal_is_audited_with_the_token()
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.ConfigPlan);

        using var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/diagnostics", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var entry = (await _factory.AuditAsync("api.refused")).Single(a => a.Via == $"api:{id}");
        Assert.Equal(owner.Id, entry.UserId);
        Assert.Contains("/api/admin/v1/diagnostics", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refusals_of_one_token_are_audited_up_to_a_limit()
    {
        var (token, id, _) = await AgentAsync(AgentScopes.ConfigPlan);

        for (var i = 0; i < AdminApiRefusals.Limit + 5; i++)
        {
            using var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.Equal(AdminApiRefusals.Limit, (await _factory.AuditAsync("api.refused")).Count(a => a.Via == $"api:{id}"));
    }

    [Fact]
    public async Task Scope_and_expired_token_refusals_share_one_audit_budget_across_addresses()
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.ConfigPlan);
        using var client = _factory.AnonymousClient();
        var address = "198.18.0." + (id % 200 + 1).ToString(CultureInfo.InvariantCulture);

        for (var i = 0; i < 3; i++)
        {
            using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", token, address), Cancel);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        await _factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == id)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Cancel));
        for (var i = 0; i < AdminApiRefusals.Limit + 5; i++)
        {
            var from = $"198.18.{i + 1}.{id % 200 + 1}";
            using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", token, from), Cancel);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("auth.token-revoked", (await ProblemAsync(response)).GetProperty("code").GetString());
        }

        var entries = (await _factory.AuditAsync("api.refused")).Concat(await _factory.AuditAsync("apitoken.refused"))
            .Where(a => a.Via == $"api:{id}").ToList();
        Assert.Equal(AdminApiRefusals.Limit, entries.Count);
        Assert.Equal(3, entries.Count(a => a.Action == "api.refused"));
        Assert.Equal(AdminApiRefusals.Limit - 3, entries.Count(a => a.Action == "apitoken.refused"));
        Assert.All(entries, a => Assert.Equal((owner.Id, owner.Username), (a.UserId, a.Username)));
    }

    [Theory]
    [InlineData(false, false, -1, HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData(true, false, -1, HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData(false, true, GroupLevels.CoAdmin, HttpStatusCode.Forbidden, "token.revoke-forbidden")]
    [InlineData(true, true, GroupLevels.CoAdmin, HttpStatusCode.Forbidden, "token.clear-forbidden")]
    [InlineData(false, true, GroupLevels.User, HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData(true, true, GroupLevels.User, HttpStatusCode.Unauthorized, "auth.required")]
    public async Task A_session_recheck_refuses_changes_after_authentication_and_before_the_write_lock(
        bool clear, bool demote, int group, HttpStatusCode status, string code)
    {
        var hook = new BeforeTokenWrite();
        using var factory = new HomePortFactory
        {
            TestServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(hook)),
        };
        var admin = await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var other = await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var (target, targetId) = await TokenAsync(factory, other, ApiToken.KindAgent, AgentScopes.Read);
        var (ended, endedId) = await TokenAsync(factory, other, ApiToken.KindAgent, AgentScopes.Read);
        await factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == endedId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Cancel));
        using var client = await factory.SignedInClientAsync(admin);
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        var antiforgery = WebUtility.HtmlDecode(AntiforgeryToken().Match(html).Groups["value"].Value);
        Assert.NotEmpty(antiforgery);

        var path = clear ? "/api/admin/v1/tokens?ended=true" : $"/api/admin/v1/tokens/{targetId}";
        using var request = Request(HttpMethod.Delete, path, null);
        request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, antiforgery);
        hook.Before = () => factory.UpdateAsync(db => demote
            ? db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, group), Cancel)
            : db.Sessions.Where(s => s.UserId == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel));

        using var response = await client.SendAsync(request, Cancel);

        Assert.True(hook.Ran);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await ProblemAsync(response)).GetProperty("code").GetString());
        Assert.True(await factory.QueryAsync(db => db.ApiTokens.AnyAsync(t => t.Id == targetId && t.Revoked == null && t.TokenHash == ApiToken.HashOf(target), Cancel)));
        Assert.True(await factory.QueryAsync(db => db.ApiTokens.AnyAsync(t => t.Id == endedId && t.Revoked != null && t.TokenHash == ApiToken.HashOf(ended), Cancel)));
        Assert.DoesNotContain(await factory.AuditAsync("apitoken.revoke"), a => a.Detail!.StartsWith($"API token {targetId} ", StringComparison.Ordinal));
        Assert.DoesNotContain(await factory.AuditAsync("apitoken.clear"), a => a.UserId == admin.Id);
    }

    private sealed class BeforeTokenWrite : DbTransactionInterceptor
    {
        public Func<Task>? Before { get; set; }

        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (eventData.IsolationLevel == System.Data.IsolationLevel.Serializable && Before is { } before)
            {
                Before = null;
                await before();
                Ran = true;
            }

            return result;
        }
    }

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex AntiforgeryToken();

    [Fact]
    public async Task A_stale_if_match_is_refused_with_the_current_etag()
    {
        var (token, _, owner) = await AgentAsync(AgentScopes.Read);
        var (target, targetId) = await TokenAsync(_factory, owner, ApiToken.KindAgent, AgentScopes.Read);

        using var read = await SendAsync(HttpMethod.Get, $"/api/admin/v1/tokens/{targetId}", token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var etag = read.Headers.ETag!.ToString();
        var view = JsonElement.Parse(await read.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("Test agent on ci for " + owner.Username, view.GetProperty("name").GetString());
        Assert.DoesNotContain(target, view.ToString(), StringComparison.Ordinal);
        // What moves while the token is used isn't part of the resource its ETag stands for...
        Assert.False(view.TryGetProperty("lastUsed", out _));
        Assert.False(view.TryGetProperty("status", out _));

        using var client = _factory.AnonymousClient();
        using var stale = Request(HttpMethod.Delete, $"/api/admin/v1/tokens/{targetId}", target);
        stale.Headers.TryAddWithoutValidation("If-Match", "\"not-the-current-one\"");
        using (var response = await client.SendAsync(stale, Cancel))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
            var problem = await ProblemAsync(response);
            Assert.Equal("precondition-failed", problem.GetProperty("code").GetString());
            Assert.Equal(etag, problem.GetProperty("etag").GetString());
            Assert.Equal(etag, response.Headers.ETag?.ToString());
        }

        // Being used meanwhile (last used, from where) isn't a change that makes the ETag stale.
        using (var use = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", target))
        {
            Assert.Equal(HttpStatusCode.OK, use.StatusCode);
        }

        await _factory.Services.GetRequiredService<ApiTokenUsage>().FlushAsync(Cancel);

        // ...it has a route of its own, without an ETag.
        using (var use = await SendAsync(HttpMethod.Get, $"/api/admin/v1/tokens/{targetId}/use", token))
        {
            Assert.Equal(HttpStatusCode.OK, use.StatusCode);
            Assert.Null(use.Headers.ETag);
            var body = JsonElement.Parse(await use.Content.ReadAsStringAsync(Cancel));
            Assert.Equal("active", body.GetProperty("status").GetString());
            Assert.NotEqual(JsonValueKind.Null, body.GetProperty("lastUsed").ValueKind);
        }

        using (var again = await SendAsync(HttpMethod.Get, $"/api/admin/v1/tokens/{targetId}", token))
        {
            Assert.Equal(etag, again.Headers.ETag!.ToString());
        }
        using var fresh = Request(HttpMethod.Delete, $"/api/admin/v1/tokens/{targetId}", target);
        fresh.Headers.TryAddWithoutValidation("If-Match", etag);
        using (var response = await client.SendAsync(fresh, Cancel))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
    }

    [Fact]
    public async Task Session_writes_need_the_antiforgery_header()
    {
        var admin = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var (_, targetId) = await TokenAsync(_factory, admin, ApiToken.KindAgent, AgentScopes.Read);
        using var client = await _factory.SignedInClientAsync(admin);

        using var response = await SendAsync(HttpMethod.Delete, $"/api/admin/v1/tokens/{targetId}", null, client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("auth.antiforgery", (await ProblemAsync(response)).GetProperty("code").GetString());
        Assert.Null(await _factory.QueryAsync(db => db.ApiTokens.Where(t => t.Id == targetId).Select(t => t.Revoked).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task High_risk_endpoints_need_admin_high_from_a_token_but_not_from_an_admin_session()
    {
        var handler = new AdminApiAccessHandler();
        var requirement = new AdminApiAccess(AgentScopes.Users, GroupLevels.CoAdmin, AdminRisk.High);

        async Task<bool> AllowedAsync(System.Security.Claims.ClaimsPrincipal principal)
        {
            var context = new Microsoft.AspNetCore.Authorization.AuthorizationHandlerContext([requirement], principal, null);
            await handler.HandleAsync(context);
            return context.HasSucceeded;
        }

        static ApiTokenAuth.Caller Token(params string[] scopes) => new(7, "agent", scopes) { OwnerId = 1, OwnerName = "alex", Kind = ApiToken.KindAgent };

        Assert.False(await AllowedAsync(AgentAuth.PrincipalFor(Token(AgentScopes.Users))));
        Assert.True(await AllowedAsync(AgentAuth.PrincipalFor(Token(AgentScopes.Users, AgentScopes.AdminHigh))));
        Assert.False(await AllowedAsync(AgentAuth.PrincipalFor(Token(AgentScopes.AdminHigh))));
        Assert.True(await AllowedAsync(Sessions.CreatePrincipal(1, "alex", GroupLevels.Admin, "s")));
        Assert.False(await AllowedAsync(Sessions.CreatePrincipal(2, "bob", GroupLevels.User, "s")));
    }

    [Fact]
    public async Task The_openapi_document_lists_only_the_admin_api_with_scopes_and_no_secrets()
    {
        var (token, _, _) = await AgentAsync(AgentScopes.Read);

        using (var anonymous = await SendAsync(HttpMethod.Get, "/openapi/v1.json", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        using var response = await SendAsync(HttpMethod.Get, "/openapi/v1.json", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var document = JsonElement.Parse(text);
        var paths = document.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("/api/admin/v1/overview", paths);
        Assert.Contains("/api/admin/v1/setup", paths);
        Assert.All(paths, path => Assert.StartsWith("/api/admin/v1/", path, StringComparison.Ordinal));
        Assert.Equal("read", document.GetProperty("paths").GetProperty("/api/admin/v1/overview").GetProperty("get").GetProperty("x-homeport-scope").GetString());
        Assert.Equal("bearer", document.GetProperty("components").GetProperty("securitySchemes").GetProperty("bearer").GetProperty("scheme").GetString());
        // The setup call takes its own kind of bearer token, which clients must still send.
        var setupSecurity = document.GetProperty("paths").GetProperty("/api/admin/v1/setup").GetProperty("post").GetProperty("security");
        Assert.True(setupSecurity.EnumerateArray().Single().TryGetProperty("setupToken", out _));
        Assert.Equal("bearer", document.GetProperty("components").GetProperty("securitySchemes").GetProperty("setupToken").GetProperty("scheme").GetString());
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);

        using var compat = await SendAsync(HttpMethod.Get, "/openapi/compat.json", token);
        Assert.Equal(HttpStatusCode.OK, compat.StatusCode);
        var routes = JsonElement.Parse(await compat.Content.ReadAsStringAsync(Cancel)).GetProperty("paths");
        // Organizr's status route is /api/v2/ itself.
        Assert.All(routes.EnumerateObject(), path => Assert.StartsWith("/api/v2", path.Name, StringComparison.Ordinal));
        Assert.Equal(GroupLevels.CoAdmin, routes.GetProperty("/api/v2/categories").GetProperty("get").GetProperty("x-homeport-group").GetInt32());
        Assert.True(routes.TryGetProperty("/api/v2/auth/{group}", out _));
        static IEnumerable<string?> Query(JsonElement operation) =>
            operation.GetProperty("parameters").EnumerateArray().Where(p => p.GetProperty("in").GetString() == "query").Select(p => p.GetProperty("name").GetString());
        Assert.Contains("includeGroups", Query(routes.GetProperty("/api/v2/users").GetProperty("get")));
        Assert.Contains("blacklist", Query(routes.GetProperty("/api/v2/auth/{group}").GetProperty("get")));
        // Every placeholder in a path is declared, as OpenAPI requires.
        Assert.All(routes.EnumerateObject(), path => Assert.All(path.Value.EnumerateObject(), operation =>
            Assert.All(System.Text.RegularExpressions.Regex.Matches(path.Name, @"\{([^}]+)\}"), placeholder =>
                Assert.Contains(operation.Value.GetProperty("parameters").EnumerateArray(), p =>
                    p.GetProperty("name").GetString() == placeholder.Groups[1].Value && p.GetProperty("in").GetString() == "path"))));
    }

    [Fact]
    public void Every_admin_api_endpoint_declares_its_scope_and_risk()
    {
        var endpoints = _factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/').StartsWith("api/admin/v1", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        Assert.NotEmpty(endpoints);
        Assert.All(endpoints, endpoint => Assert.True(
            endpoint.Metadata.GetMetadata<AdminApiAccess>() is not null ||
            endpoint.Metadata.GetMetadata<SetupEndpoints.SetupOnly>() is not null ||
            endpoint.RoutePattern.RawText!.Contains("{*", StringComparison.Ordinal),
            $"{endpoint.RoutePattern.RawText} has no RequireAdminApi"));
    }

    [Fact]
    public async Task Diagnostics_and_logs_never_carry_a_secret_or_a_token()
    {
        const string Canary = "CANARY-diagnostics-7c1f";
        await _factory.UpdateAsync(async db =>
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync("ldap.bindPassword", Canary, Cancel);
        });
        var (token, _, _) = await AgentAsync(AgentScopes.Read);

        foreach (var path in new[] { "/api/admin/v1/diagnostics", "/api/admin/v1/diagnostics?format=text", "/api/admin/v1/overview", "/api/admin/v1/tokens" })
        {
            using var response = await SendAsync(HttpMethod.Get, path, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(Cancel);
            Assert.DoesNotContain(Canary, body, StringComparison.Ordinal);
            Assert.DoesNotContain(token, body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(_factory.Logs.Entries, entry => entry.Message.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reads_by_a_token_are_counted_into_one_audit_entry()
    {
        var (token, id, owner) = await AgentAsync(AgentScopes.Read);
        for (var i = 0; i < 3; i++)
        {
            using var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await _factory.Services.GetRequiredService<AdminApiReads>().FlushAsync(Cancel);

        using (var response = await SendAsync(HttpMethod.Get, "/api/admin/v1/overview", token))
        {
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        await _factory.Services.GetRequiredService<AdminApiReads>().FlushAsync(Cancel);
        var entry = (await _factory.AuditAsync("api.reads")).First(a => a.Via == $"api:{id}");
        Assert.Equal(owner.Id, entry.UserId);
        Assert.Contains("3 read(s) of overview", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_only_works_from_its_networks()
    {
        var owner = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var (created, error) = await ApiTokensAdmin.CreateAsync(AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null)),
            new ApiTokensAdmin.TokenRequest(null, 1, [AgentScopes.Read]) { Kind = ApiToken.KindAgent, AgentName = "fenced", AllowedNetworks = "192.0.2.0/24" }, Cancel);
        Assert.Null(error);
        Assert.Equal($"fenced for {owner.Username}", created!.Name);

        using var client = _factory.AnonymousClient();
        using (var inside = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", created.Token, "192.0.2.9"), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        }

        using var outside = await client.SendAsync(Request(HttpMethod.Get, "/api/admin/v1/overview", created.Token, "198.51.100.77"), Cancel);
        Assert.Equal(HttpStatusCode.Unauthorized, outside.StatusCode);
    }
}
