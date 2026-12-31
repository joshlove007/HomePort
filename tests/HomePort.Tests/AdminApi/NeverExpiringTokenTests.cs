using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>
/// Service tokens that never expire: only limited to networks, never with "apply without approval" or admin:high,
/// whichever setting comes second.
/// </summary>
public sealed class NeverExpiringTokenTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private const string Lan = "192.0.2.0/24";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ApiToken.KindService, "rigging", null, AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", "0.0.0.0/0", AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", "0.0.0.0/1 128.0.0.0/1", AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", "192.0.2.0/24 ::/0", AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", "::ffff:0:0/96", AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", "::/16", AgentScopes.Read)]
    [InlineData(ApiToken.KindService, "rigging", Lan, AgentScopes.LogbookWrite)]
    [InlineData(ApiToken.KindAgent, null, Lan, AgentScopes.Read)]
    [InlineData(ApiToken.KindScript, null, Lan, AgentScopes.Read)]
    public async Task Only_a_service_token_limited_to_networks_can_be_made_without_an_end_date(string kind, string? owns, string? networks, string scope)
    {
        var (owner, code) = await AdminAsync();

        var (created, error) = await CreateAsync(owner, code(0), networks, kind, owns, scope);

        Assert.Null(created);
        Assert.Equal("token.never-expires", error?.Code);
    }

    [Theory]
    [InlineData("2600::/8", false)]
    [InlineData("2000::/8 2400::/8 2600::/8 2800::/8 2a00::/8 2c00::/8", false)]
    [InlineData("2001:db8::/47", false)]
    [InlineData("2001:db8::/48", true)]
    [InlineData("fd00::/8 fc00::/7", true)]
    [InlineData("fc00::/6", false)]
    [InlineData("fe80::/10 169.254.0.0/16", true)]
    [InlineData("fe80::/9", false)]
    [InlineData("::1 127.0.0.0/8", true)]
    [InlineData("10.0.0.0/8 172.16.0.0/12 192.168.0.0/16", true)]
    [InlineData("172.16.0.0/11", false)]
    [InlineData("::ffff:10.0.0.0/104", true)]
    [InlineData("203.0.113.0/24", true)]
    [InlineData("203.0.112.0/23", false)]
    [InlineData("::ffff:203.0.113.0/120", true)]
    [InlineData("::ffff:203.0.112.0/119", false)]
    [InlineData("::/64", false)]
    [InlineData("64:ff9b::/96", false)]
    [InlineData("64:ff9b::/48", false)]
    [InlineData("64:ff9b:1::/48", false)]
    [InlineData("64:ff9b:1::/96", false)]
    [InlineData("64:ff9b:1::cb00:7100/120", true)]
    [InlineData("64:ff9b:2::/48", true)]
    [InlineData("2001::/32", false)]
    [InlineData("2001:0:4136::/48", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]
    [InlineData("192.168.1.0/24 2001:0:4136::/48", false)]
    [InlineData("2001:1::/48", true)]
    [InlineData("2001:4860::/48", true)]
    [InlineData("1.0.0.0/8 2.0.0.0/8 3.0.0.0/8 4.0.0.0/8 5.0.0.0/8 6.0.0.0/8 7.0.0.0/8 8.0.0.0/8 9.0.0.0/8 11.0.0.0/8", false)]
    [InlineData("192.168.1.0/24 2600::/8", false)]
    public void Private_networks_can_be_any_size_and_public_ones_only_narrow(string networks, bool allowed) =>
        Assert.Equal(allowed, ApiTokensAdmin.NeverExpiresRefusal(ApiToken.KindService, [AgentScopes.Read], networks, trusted: false) is null);

    [Fact]
    public async Task Making_one_is_confirmed_audited_and_raises_an_alert()
    {
        var (owner, code) = await AdminAsync();
        Assert.Equal("token.never-expires-code", (await CreateAsync(owner, "wrong", Lan)).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(owner, code(0), Lan, ApiToken.KindService, "rigging", AgentScopes.AdminHigh)).Error?.Code);

        var (created, error) = await CreateAsync(owner, code(0), "10.0.0.0/8 fd00::/8");

        Assert.Null(error);
        Assert.True((await RowAsync(created!.Id)).NeverExpires);
        Assert.Contains(await factory.AuditAsync("apitoken.create"), a => a.Detail!.StartsWith($"API token {created.Id} ", StringComparison.Ordinal) && a.Detail.Contains("never expires", StringComparison.Ordinal));
        var entry = Assert.Single(await factory.AuditAsync(ApiTokensAdmin.NeverExpiresAction), a => a.Detail == $"API token {created.Id}");

        await using var scope = factory.Services.CreateAsyncScope();
        var raised = new List<SecurityAlert>();
        var scan = new ScanContext(scope.ServiceProvider.GetRequiredService<HomePortDb>(), new SecurityAlertSettings(), new FailedSignInCounter(), raised.Add, new SecurityAlertState());
        await AuditAlerts.ClassifyAsync(scan, entry, Cancel);
        var alert = Assert.Single(raised);
        Assert.Equal(SecurityEvent.ProtectionOff, alert.Event);
        Assert.True(alert.Always);
    }

    [Fact]
    public async Task It_works_from_its_networks_and_the_api_and_pages_say_never()
    {
        var (owner, code) = await AdminAsync();
        var (created, _) = await CreateAsync(owner, code(0), Lan);

        using var inside = await GetAsync($"/api/admin/v1/tokens/{created!.Id}", created.Token, "192.0.2.7");
        using var outside = await GetAsync($"/api/admin/v1/tokens/{created.Id}", created.Token, "198.51.100.7");
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Equal(JsonValueKind.Null, JsonElement.Parse(await inside.Content.ReadAsStringAsync(Cancel)).GetProperty("expires").ValueKind);
        Assert.Equal(HttpStatusCode.Unauthorized, outside.StatusCode);

        using var client = await factory.SignedInClientAsync(owner);
        var list = await client.GetStringAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel);
        var page = await client.GetStringAsync(new Uri($"/admin/api-tokens/{created.Id}", UriKind.Relative), Cancel);
        Assert.Contains("never expires", list, StringComparison.Ordinal);
        Assert.Contains("Never expires", page, StringComparison.Ordinal);
        Assert.Contains("Set end date", page, StringComparison.Ordinal);
        // The owner's made-up name is random and can hold any digits.
        Assert.DoesNotContain("9999", (list + page).Replace(owner.Username, string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Its_networks_can_change_but_not_go_and_it_never_gets_logbook_scope()
    {
        var (owner, code) = await AdminAsync();
        var (created, _) = await CreateAsync(owner, code(0), Lan);

        Assert.Equal("token.never-expires", (await UpdateAsync(owner, created!.Id, [AgentScopes.Read], null, code(1)))?.Code);
        Assert.Equal("token.never-expires", (await UpdateAsync(owner, created.Id, [AgentScopes.Read], "0.0.0.0/0", code(1)))?.Code);
        Assert.Equal("token.never-expires", (await UpdateAsync(owner, created.Id, [AgentScopes.Read], "2600::/8", code(1)))?.Code);
        Assert.Equal("token.never-expires", (await UpdateAsync(owner, created.Id, [AgentScopes.LogbookWrite], Lan, code(1)))?.Code);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, created.Id, [AgentScopes.AdminHigh], Lan, code(1)))?.Code);
        Assert.Null(await UpdateAsync(owner, created.Id, [AgentScopes.Read], "192.0.2.10", null));
        Assert.Equal("192.0.2.10/32", (await RowAsync(created.Id)).AllowedNetworks);
        Assert.True((await RowAsync(created.Id)).NeverExpires);
    }

    [Fact]
    public async Task One_whose_networks_went_some_other_way_is_refused()
    {
        var (owner, code) = await AdminAsync();
        var (created, _) = await CreateAsync(owner, code(0), Lan);
        await factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == created!.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.AllowedNetworks, (string?)null), Cancel));

        using var response = await GetAsync("/api/admin/v1/tokens", created!.Token, "192.0.2.7");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task It_and_apply_without_approval_exclude_each_other_whichever_comes_second()
    {
        var (owner, code) = await AdminAsync();
        var (endless, _) = await CreateAsync(owner, code(-1), Lan, scopes: AgentScopes.ConfigPlan);
        Assert.Equal("token.trust-never-expires", (await OnPageAsync(owner, call => ApiTokenTrust.SetAsync(call, endless!.Id, true, code(0), Cancel)))?.Code);

        Assert.Null(await OnPageAsync(owner, call => ApiTokensAdmin.ExtendAsync(call, endless!.Id, 30, null, Cancel)));
        Assert.InRange((await RowAsync(endless!.Id)).Expires, DateTime.UtcNow.AddDays(29), DateTime.UtcNow.AddDays(31));
        Assert.Null(await OnPageAsync(owner, call => ApiTokenTrust.SetAsync(call, endless.Id, true, code(0), Cancel)));
        Assert.Equal("token.never-expires", (await NeverAsync(owner, endless.Id, code(1)))?.Code);
        Assert.False((await RowAsync(endless.Id)).NeverExpires);
    }

    [Fact]
    public async Task Its_owner_can_take_the_end_date_away_later_with_a_code_and_revoke_it()
    {
        var (owner, code) = await AdminAsync();
        var (other, _) = await AdminAsync();
        var (created, _) = await CreateAsync(owner, null, Lan, neverExpires: false);

        Assert.Equal("token.extend-owner", (await NeverAsync(other, created!.Id, null))?.Code);
        Assert.Equal("token.never-expires-code", (await NeverAsync(owner, created.Id, null))?.Code);
        Assert.Null(await NeverAsync(owner, created.Id, code(0)));
        Assert.True((await RowAsync(created.Id)).NeverExpires);
        Assert.Single(await factory.AuditAsync(ApiTokensAdmin.NeverExpiresAction), a => a.Detail == $"API token {created.Id}");

        Assert.Null(await OnPageAsync(owner, call => ApiTokensAdmin.RevokeAsync(call, created.Id, null, Cancel)));
        using var response = await GetAsync("/api/admin/v1/tokens", created.Token, "192.0.2.7");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_command_line_makes_one_with_networks_and_refuses_one_without()
    {
        var (owner, _) = await AdminAsync();
        string[] service = ["create-token", "--for", owner.Username, "--service", "Rigging on nas", "--owns", "rigging", "--never-expires"];
        Assert.Null(AdminCommands.Parse([.. service, "--days", "30"]));
        Assert.Null(AdminCommands.Parse([.. service, "--never-expires"]));

        using var refused = new StringWriter();
        Assert.Equal(1, await AdminTokenCommand.RunAsync(AdminCommands.Parse(service)!, factory.Services, refused));
        Assert.Empty(refused.ToString());

        using var output = new StringWriter();
        Assert.Equal(0, await AdminTokenCommand.RunAsync(AdminCommands.Parse([.. service, "--from", Lan])!, factory.Services, output));
        var hash = ApiToken.HashOf(output.ToString().Trim());
        var row = await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.TokenHash == hash, Cancel));
        Assert.True(row.NeverExpires);
        Assert.Single(await factory.AuditAsync(ApiTokensAdmin.NeverExpiresAction), a => a.Detail == $"API token {row.Id}");
    }

    /// <summary>An Admin with two-factor sign-in, and their codes: each step (-1, 0, 1) works once, in that order.</summary>
    private async Task<(User Admin, Func<int, string> Code)> AdminAsync()
    {
        var admin = await factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var secret = Totp.NewSecret();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), secret, Cancel);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        return (admin, offset => Totp.Code(secret, step + offset));
    }

    private async Task<T> OnPageAsync<T>(User admin, Func<AdminCall, Task<T>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await action(AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null)));
    }

    private Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> CreateAsync(User owner, string? code, string? networks,
        string kind = ApiToken.KindService, string? owns = "rigging", string scopes = AgentScopes.Read, bool neverExpires = true) =>
        OnPageAsync(owner, call => ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(Unique("token"), 1, [scopes])
        {
            Kind = kind, AgentName = "Rigging on nas", OwnerScope = owns, AllowedNetworks = networks, NeverExpires = neverExpires, TwoFactorCode = code,
        }, Cancel));

    private Task<AdminError?> UpdateAsync(User owner, int id, string[] scopes, string? networks, string? code) =>
        OnPageAsync(owner, call => ApiTokensAdmin.UpdateAsync(call, id, scopes, networks, code, Cancel));

    private Task<AdminError?> NeverAsync(User owner, int id, string? code) =>
        OnPageAsync(owner, call => ApiTokensAdmin.SetNeverExpiresAsync(call, id, code, Cancel));

    private Task<ApiToken> RowAsync(int id) => factory.QueryAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(t => t.Id == id, Cancel));

    private async Task<HttpResponseMessage> GetAsync(string path, string token, string from)
    {
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, from);
        return await client.SendAsync(request, Cancel);
    }
}
