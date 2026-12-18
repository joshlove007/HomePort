using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #4-12, 62, 63: password sign-in, the session token and its cookie.</summary>
public sealed class SignInCases(ParityEnvironment env)
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    [ParityFact]
    public async Task Case04_wrong_password_is_401_without_a_session()
    {
        var result = await env.AssertSameAsync(Login(new() { ["username"] = "alice", ["password"] = "wrong" }));

        Assert.Equal(401, result.HomePort.Status);
        Assert.DoesNotContain(result.HomePort.CookiesSet(), c => c.Name == SessionCookie);
    }

    [ParityFact]
    public async Task Case05_too_many_attempts_is_403_with_a_lockout_cookie()
    {
        var result = await env.AssertSameAsync(Login(new() { ["username"] = "alice", ["password"] = "wrong", ["loginAttempts"] = "6" }), new() { Divergences = [KnownDivergences.HardenedSessionCookie] });

        Assert.Equal(403, result.HomePort.Status);
        Assert.Contains(result.HomePort.CookiesSet(), c => c.Name == "lockout" && c.HttpOnly);
    }

    [ParityFact]
    public async Task Case06_json_sign_in_is_case_insensitive_httponly_and_lasts_a_day()
    {
        var alice = env.Install.User("alice");
        var request = ParityRequest.Post("/api/v2/login") with { Json = JsonSerializer.Serialize(new { username = "ALICE", password = alice.Password }) };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.HardenedSessionCookie] });

        AssertHardenedSession(result.HomePort, TimeSpan.FromDays(1));
    }

    [ParityFact]
    public async Task Case07_remember_me_is_httponly_and_lasts_remember_me_days()
    {
        var alice = env.Install.User("alice");
        var request = ParityRequest.Post("/api/v2/login") with { Json = JsonSerializer.Serialize(new { username = "alice", password = alice.Password, remember = 1 }) };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.HardenedSessionCookie] });

        // rememberMeDays defaults to 7 (settings.md).
        AssertHardenedSession(result.HomePort, TimeSpan.FromDays(7));
    }

    [ParityFact]
    public async Task Case08_email_works_as_the_username()
    {
        var alice = env.Install.User("alice");

        var result = await env.AssertSameAsync(Login(new() { ["username"] = alice.Email, ["password"] = alice.Password }), new() { Divergences = [KnownDivergences.HardenedSessionCookie] });

        Assert.Equal(200, result.HomePort.Status);
    }

    [ParityFact(Skip = "Case 9 needs a throwaway LDAP directory in the harness (both mode, auto-created user).")]
    public void Case09_ldap_user_is_created_on_first_sign_in()
    {
    }

    [ParityFact(Skip = "Case 10 needs a throwaway LDAP directory the harness can stop (both mode, local fallback).")]
    public void Case10_ldap_down_falls_back_to_the_synced_local_hash()
    {
    }

    [ParityFact]
    public async Task Case11_session_token_is_an_hs256_jwt_with_organizr_claims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var claims = new List<IReadOnlyCollection<string>>();
        foreach (var target in new[] { env.HomePort, env.Fork })
        {
            var cookies = await target.SignInAsync("alice", cancellationToken);
            var token = cookies.Split("; ").Single(c => c.StartsWith(SessionCookie + "=", StringComparison.Ordinal))[(SessionCookie.Length + 1)..];
            var parts = token.Split('.');
            Assert.Equal(3, parts.Length);

            var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
            var payload = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!.AsObject();
            var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(env.Install.OrganizrHash), Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));

            Assert.Equal("HS256", header["alg"]?.ToString());
            Assert.Equal("Organizr", payload["iss"]?.ToString());
            Assert.Equal("Organizr", payload["aud"]?.ToString());
            Assert.Equal(env.Install.UserId("alice").ToString(System.Globalization.CultureInfo.InvariantCulture), payload["userID"]?.ToString());
            Assert.True(CryptographicOperations.FixedTimeEquals(signature, Base64Url.DecodeFromChars(parts[2])), $"{target.Name}: the signature doesn't verify with organizrHash.");
            claims.Add([.. payload.Select(p => p.Key).Order(StringComparer.Ordinal)]);
        }

        Assert.Superset(new HashSet<string> { "name", "group", "groupID", "email", "image", "userID" }, claims[0].ToHashSet());
        // HomePort adds one claim of its own, sid, naming the HomePort session behind the token (development.md).
        Assert.Equal(claims[1], claims[0].Where(c => c != "sid").ToList());
        Assert.Contains("sid", claims[0]);
    }

    [ParityFact]
    public async Task Case12_token_me_returns_the_signed_in_user()
    {
        var rules = new ParityRules { SameValues = ["response.data.username", "response.data.groupID", "response.data.loggedin", "response.data.userID"] };

        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/token/me") with { As = "alice" }, rules);

        Assert.Equal("alice", result.HomePort.Value("response.data.username"));
        Assert.Equal("4", result.HomePort.Value("response.data.groupID"));
        Assert.Equal("true", result.HomePort.Value("response.data.loggedin"));
    }

    [ParityFact]
    public async Task Case62_session_cookie_over_https_is_samesite_none_secure_httponly()
    {
        var alice = env.Install.User("alice");
        var request = Login(new() { ["username"] = alice.Username, ["password"] = alice.Password }) with
        {
            Headers = new Dictionary<string, string> { ["X-Forwarded-Proto"] = "https" },
        };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.HardenedSessionCookie] });

        var session = Assert.Single(result.HomePort.CookiesSet().Where(c => c.Name == SessionCookie).DistinctBy(c => c.Domain));
        Assert.True(session.Secure && session.HttpOnly, "The session cookie must be Secure and HttpOnly over HTTPS.");
        Assert.Equal("none", session.SameSite);
    }

    [ParityFact]
    public async Task Case63_cookie_domain_keeps_three_labels_for_co_uk()
    {
        var alice = env.Install.User("alice");
        var request = Login(new() { ["username"] = alice.Username, ["password"] = alice.Password }) with
        {
            Headers = new Dictionary<string, string> { ["Host"] = "portal.example.co.uk" },
        };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.HardenedSessionCookie, KnownDivergences.ExplicitCookieDomain] });

        // Organizr derives the parent domain; HomePort only suggests it on the settings page and stays host-only until
        // the admin sets HomePort__CookieDomain (auth-and-sso.md §9.10).
        Assert.Contains(result.Baseline.CookiesSet(), c => c.Name == SessionCookie && c.Domain == ".example.co.uk");
        Assert.All(result.HomePort.CookiesSet().Where(c => c.Name == SessionCookie), c => Assert.Null(c.Domain));
        Assert.Equal(".example.co.uk", HomePort.Web.Auth.CompatCookies.SuggestCookieDomain("portal.example.co.uk"));
    }

    private string SessionCookie => $"organizr_token_{env.Install.Uuid}";

    private static ParityRequest Login(Dictionary<string, string> form) => ParityRequest.Post("/api/v2/login") with { Form = form };

    /// <summary>
    /// The session cookie lasts <paramref name="expected"/> and is always HttpOnly, also over plain HTTP where Organizr
    /// leaves it script-readable (auth-and-sso.md §9.10, <see cref="KnownDivergences.HardenedSessionCookie"/>).
    /// </summary>
    private void AssertHardenedSession(ResponseSnapshot snapshot, TimeSpan expected)
    {
        var sessions = snapshot.CookiesSet().Where(c => c.Name == SessionCookie).ToList();
        Assert.NotEmpty(sessions);
        foreach (var session in sessions)
        {
            Assert.True(session.HttpOnly, $"{snapshot.Target}: the session cookie (domain {session.Domain ?? "none"}) must be HttpOnly.");
            var lifetime = session.Lifetime(snapshot.Date);
            Assert.NotNull(lifetime);
            Assert.InRange(lifetime.Value, expected - Tolerance, expected + Tolerance);
        }
    }
}
