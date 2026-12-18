using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #36-41: user and group rules.</summary>
public sealed class UsersAndGroupsCases(ParityEnvironment env)
{
    [ParityFact]
    public async Task Case36_new_user_needs_a_valid_email()
    {
        var request = ParityRequest.Post("/api/v2/users") with
        {
            As = "admin",
            Json = """{"username":"zed","password":"zed-parity","email":"not-an-email"}""",
        };

        var result = await env.AssertSameAsync(request);

        Assert.Equal(409, result.HomePort.Status);
        Assert.Equal("Email is not a valid email", result.HomePort.Value("response.message"));
    }

    [ParityFact]
    public async Task Case37_user_cannot_make_themself_admin()
    {
        var request = ParityRequest.Put($"/api/v2/users/{env.Install.UserId("alice")}") with { As = "alice", Json = """{"group_id":0}""" };

        var result = await env.AssertSameAsync(request, new() { Divergences = [KnownDivergences.NoEmptyGroupOrPromotion] });

        Assert.Equal(401, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case38_co_admin_cannot_edit_an_admin()
    {
        var request = ParityRequest.Put($"/api/v2/users/{env.Install.UserId("admin")}") with { As = "bob", Json = """{"email":"boss@example.test"}""" };

        var result = await env.AssertSameAsync(request);

        Assert.Equal(401, result.HomePort.Status);
        Assert.Equal("Cannot update admin unless you are admin", result.HomePort.Value("response.message"));
    }

    [ParityFact]
    public async Task Case39_admin_cannot_delete_themself()
    {
        var result = await env.AssertSameAsync(ParityRequest.Delete($"/api/v2/users/{env.Install.UserId("admin")}") with { As = "admin" });

        Assert.Equal(409, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case40_group_with_users_cannot_be_deleted()
    {
        var (baseline, homePort) = await PerGroupRowAsync(4, row => ParityRequest.Delete($"/api/v2/groups/{row}") with { WithApiKey = true });

        Assert.Equal(409, homePort.Status);
        Assert.Equal("Cannot delete group as group still has users assigned to it", homePort.Value("response.message"));
        ParityAssert.Same(ParityRequest.Delete("/api/v2/groups/{row}"), baseline, homePort, ParityRules.Default);
    }

    [ParityFact]
    public async Task Case41_group_level_cannot_change()
    {
        var family = env.Install.CustomGroups[0].GroupId;
        var (baseline, homePort) = await PerGroupRowAsync(family, row => ParityRequest.Put($"/api/v2/groups/{row}") with { WithApiKey = true, Json = """{"group_id":7}""" });

        Assert.Equal(409, homePort.Status);
        Assert.Equal("Cannot change group_id", homePort.Value("response.message"));
        ParityAssert.Same(ParityRequest.Put("/api/v2/groups/{row}"), baseline, homePort, ParityRules.Default);
    }

    /// <summary>Group routes take the row id, which each target numbers its own way; look it up by level first.</summary>
    private async Task<(ResponseSnapshot Baseline, ResponseSnapshot HomePort)> PerGroupRowAsync(int level, Func<string, ParityRequest> request)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var answers = new Dictionary<string, ResponseSnapshot>();
        foreach (var target in new[] { env.HomePort, env.Fork })
        {
            var groups = await target.SendAsync(ParityRequest.Get("/api/v2/groups") with { WithApiKey = true }, cancellationToken);
            if (target.IsHomePort)
            {
                ParityAssert.SkipIfMissing(groups, ParityRequest.Get("/api/v2/groups"));
                await target.SkipIfApiKeyIgnoredAsync(ParityRequest.Get("/api/v2/groups") with { WithApiKey = true }, groups, cancellationToken);
            }

            var list = groups.Node("response.data.groups") as JsonArray ?? groups.Node("response.data") as JsonArray;
            var row = list?.FirstOrDefault(g => g?["group_id"]?.ToString() == level.ToString(System.Globalization.CultureInfo.InvariantCulture))?["id"]?.ToString()
                ?? throw new InvalidOperationException($"{target.Name}: no group row for level {level}.");
            answers[target.Name] = await target.SendAsync(request(row), cancellationToken);
        }

        ParityAssert.SkipIfMissing(answers[env.HomePort.Name], request("{row}"), answers[env.Fork.Name]);
        return (answers[env.Fork.Name], answers[env.HomePort.Name]);
    }
}
