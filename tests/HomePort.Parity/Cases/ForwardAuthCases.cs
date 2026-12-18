namespace HomePort.Parity;

/// <summary>compatibility.md §E #13-24: the forward-auth endpoint the nginx gate calls (§A).</summary>
public sealed class ForwardAuthCases(ParityEnvironment env)
{
    private const string ClientIp = "10.20.30.40";

    private static readonly ParityRules Identity = new()
    {
        SameHeaders = ["X-Organizr-User", "X-Organizr-Email", "X-Organizr-Group"],
        SameValues = ["response.data.user", "response.data.group", "response.data.email", "response.data.requested_group"],
    };

    [ParityFact]
    public async Task Case13_allowed_user_gets_the_identity_headers()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth/4") with { As = "alice" }, Identity);

        Assert.Equal(200, result.HomePort.Status);
        Assert.Equal("alice", result.HomePort.Header("X-Organizr-User"));
        Assert.Equal("4", result.HomePort.Header("X-Organizr-Group"));
        Assert.Equal(env.Install.User("alice").Email, result.HomePort.Header("X-Organizr-Email"));
    }

    [ParityFact]
    public async Task Case14_user_above_the_threshold_is_401()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth/1") with { As = "alice" }, Identity);

        Assert.Equal(401, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case15_any_method_works()
    {
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Post, HttpMethod.Put })
        {
            var result = await env.AssertSameAsync(new ParityRequest(method, "/api/v2/auth/1") { As = "bob" }, Identity);

            Assert.Equal(200, result.HomePort.Status);
            Assert.Equal("bob", result.HomePort.Header("X-Organizr-User"));
        }
    }

    [ParityFact]
    public async Task Case16_api_key_is_the_organizr_api_user()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth/0") with { WithApiKey = true }, Identity);

        Assert.Equal(200, result.HomePort.Status);
        Assert.Equal("Organizr API", result.HomePort.Header("X-Organizr-User"));
    }

    [ParityFact]
    public async Task Case17_guest_passes_999()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth/999"), Identity);

        Assert.Equal(200, result.HomePort.Status);
        Assert.Equal("Guest", result.HomePort.Header("X-Organizr-User"));
        Assert.Equal("999", result.HomePort.Header("X-Organizr-Group"));
    }

    [ParityFact]
    public async Task Case18_allow_list_admits_the_client_without_identity()
    {
        var request = ParityRequest.Get($"/api/v2/auth/0/whitelist/{ClientIp}") with { Headers = FromClient() };

        var result = await env.AssertSameAsync(request, Identity with { Divergences = [KnownDivergences.TrustedProxiesOnly] });

        Assert.Equal(200, result.HomePort.Status);
        Assert.Equal("User is whitelisted", result.HomePort.Value("response.message"));
        Assert.Null(result.HomePort.Header("X-Organizr-User"));
    }

    [ParityFact]
    public async Task Case19_deny_list_refuses_the_client()
    {
        var request = ParityRequest.Get($"/api/v2/auth/999/blacklist/{ClientIp}") with { Headers = FromClient() };

        var result = await env.AssertSameAsync(request, Identity with { Divergences = [KnownDivergences.TrustedProxiesOnly] });

        Assert.Equal(401, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case20_unknown_list_type_is_401()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth/1/bogus"), Identity);

        Assert.Equal(401, result.HomePort.Status);
        Assert.Equal("bogus is not a valid type", result.HomePort.Value("response.message"));
    }

    [ParityFact]
    public async Task Case21_tab_name_uses_that_tabs_group()
    {
        var tab = env.Install.Tab("Movies");

        var bob = await env.AssertSameAsync(ParityRequest.Get($"/api/v2/auth/{tab.Name}") with { As = "bob" }, Identity);
        var alice = await env.AssertSameAsync(ParityRequest.Get($"/api/v2/auth/{tab.Name}") with { As = "alice" }, Identity);

        Assert.Equal(200, bob.HomePort.Status);
        Assert.Equal(401, alice.HomePort.Status);
    }

    [ParityFact]
    public async Task Case22_legacy_group_query()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/auth?group=1") with { As = "bob" }, Identity);

        Assert.Equal(200, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case23_garbage_cookie_is_a_guest()
    {
        var cookie = $"organizr_token_{env.Install.Uuid}";
        var request = ParityRequest.Get("/api/v2/auth/999") with { Cookie = $"{cookie}=garbage" };

        var result = await env.AssertSameAsync(request, Identity with { Divergences = [KnownDivergences.VerifiedSignatures, KnownDivergences.NoForwardAuthCookies] });

        Assert.Equal("Guest", result.HomePort.Header("X-Organizr-User"));
        Assert.Empty(result.HomePort.Cookies);
    }

    [ParityFact]
    public async Task Case24_logout_ends_the_session_for_the_gate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var answers = new Dictionary<string, (ResponseSnapshot Logout, ResponseSnapshot After)>();
        foreach (var target in new[] { env.HomePort, env.Fork })
        {
            var cookies = await target.SignInAsync("alice", cancellationToken);
            var logout = await target.SendAsync(ParityRequest.Get("/api/v2/logout") with { Cookie = cookies }, cancellationToken);
            if (target.IsHomePort)
            {
                ParityAssert.SkipIfMissing(logout, ParityRequest.Get("/api/v2/logout"));
            }

            answers[target.Name] = (logout, await target.SendAsync(ParityRequest.Get("/api/v2/auth/4") with { Cookie = cookies }, cancellationToken));
        }

        var (homePortLogout, homePortAfter) = answers[env.HomePort.Name];
        var (forkLogout, forkAfter) = answers[env.Fork.Name];
        ParityAssert.Same(ParityRequest.Get("/api/v2/logout"), forkLogout, homePortLogout, ParityRules.Default);
        ParityAssert.Same(ParityRequest.Get("/api/v2/auth/4"), forkAfter, homePortAfter, Identity with { Divergences = [KnownDivergences.NoForwardAuthCookies] });
        Assert.Equal(200, homePortLogout.Status);
        Assert.Equal(401, homePortAfter.Status);
        Assert.Empty(homePortAfter.Cookies);
    }

    private static Dictionary<string, string> FromClient() => new() { ["X-Forwarded-For"] = ClientIp, ["X-Real-IP"] = ClientIp };
}
