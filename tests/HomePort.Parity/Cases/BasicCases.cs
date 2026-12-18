namespace HomePort.Parity;

/// <summary>compatibility.md §E #1-3: liveness, status and the unknown-route envelope.</summary>
public sealed class BasicCases(ParityEnvironment env)
{
    [ParityFact]
    public async Task Case01_ping_answers_pong()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/ping"), new() { SameValues = ["response.data"] }, Baselines.Both);

        Assert.Equal("pong", result.HomePort.Value("response.data"));
    }

    [ParityFact]
    public async Task Case02_status_says_launch()
    {
        var rules = new ParityRules { SameValues = ["response.data.action"], Divergences = [KnownDivergences.StatusOmitsHostDetails] };

        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/status"), rules, Baselines.Both);

        Assert.Equal("launch", result.HomePort.Value("response.data.action"));
    }

    [ParityFact]
    public async Task Case03_unknown_route_answers_the_404_envelope_for_any_method()
    {
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
        {
            var rules = new ParityRules { SameValues = ["response.data.endpoint", "response.data.method"] };

            var result = await env.AssertSameAsync(new ParityRequest(method, "/api/v2/nope"), rules, Baselines.Both);

            Assert.Equal(404, result.HomePort.Status);
            Assert.Equal("/api/v2/nope", result.HomePort.Value("response.data.endpoint"));
            Assert.Equal(method.Method, result.HomePort.Value("response.data.method"));
        }
    }
}
