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

public sealed class TokenUpdateTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_the_owner_can_edit_an_active_token_on_the_page()
    {
        var owner = await factory.AddUserAsync(Unique("owner"), GroupLevels.Admin);
        var other = await factory.AddUserAsync(Unique("other"), GroupLevels.Admin);
        var token = await MakeAsync(owner, ApiToken.KindScript, null, AgentScopes.Read);

        Assert.Equal("token.update-owner", (await UpdateAsync(other, token, [AgentScopes.Read], null))?.Code);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var caller = new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null);
            var call = new AdminCall(scope.ServiceProvider, caller, AdminVia.Token(token, "agent"));
            Assert.Equal("token.update-forbidden", (await ApiTokensAdmin.UpdateAsync(call, token, [AgentScopes.Read], null, null, Cancel))?.Code);
        }
        Assert.Equal("token.not-found", (await UpdateAsync(owner, int.MaxValue, [AgentScopes.Read], null))?.Code);
        await factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == token).ExecuteUpdateAsync(s => s.SetProperty(t => t.Expires, DateTime.UtcNow.AddDays(-1)), Cancel));
        Assert.Equal("token.ended", (await UpdateAsync(owner, token, [AgentScopes.Read], null))?.Code);
    }

    [Fact]
    public async Task Any_new_scope_needs_a_fresh_code_but_narrowing_does_not()
    {
        var owner = await factory.AddUserAsync(Unique("owner"), GroupLevels.Admin);
        var token = await MakeAsync(owner, ApiToken.KindScript, null, AgentScopes.Read);
        Assert.Equal("token.update-needs-2fa", (await UpdateAsync(owner, token, [AgentScopes.Read, AgentScopes.ConfigPlan], null))?.Code);
        var secret = await SetCodeAsync(owner);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        var code = Totp.Code(secret, step);
        Assert.Equal("token.update-code", (await UpdateAsync(owner, token, [AgentScopes.Read, AgentScopes.ConfigPlan], null, "wrong"))?.Code);
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read, AgentScopes.ConfigPlan], null, code));
        Assert.Equal("token.update-code", (await UpdateAsync(owner, token, [AgentScopes.Read, AgentScopes.ConfigPlan, AgentScopes.ConfigApply], null, code))?.Code);
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read], null));
        var row = await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == token, Cancel));
        Assert.Equal(AgentScopes.Read, row.Scopes);
        var audit = (await factory.AuditAsync(ApiTokensAdmin.UpdateAction)).Where(a => a.Detail!.StartsWith($"API token {token} ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, audit.Count);
        Assert.Contains(audit, a => a.Detail!.Contains("scopes read to read config:plan", StringComparison.Ordinal));
        Assert.Contains(audit, a => a.Detail!.Contains("scopes read config:plan to read", StringComparison.Ordinal));
        Assert.Single(await factory.AuditAsync(ApiTokensAdmin.WidenedAction), a => a.Detail == $"API token {token}");
    }

    [Fact]
    public async Task Service_and_agent_editing_reuses_creation_rules_and_high_cannot_be_added()
    {
        var owner = await factory.AddUserAsync(Unique("owner"), GroupLevels.Admin);
        var service = await MakeAsync(owner, ApiToken.KindService, "rigging", AgentScopes.Read);
        var agent = await MakeAsync(owner, ApiToken.KindAgent, null, AgentScopes.Read);
        var script = await MakeAsync(owner, ApiToken.KindScript, null, AgentScopes.Read);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, service, [ApiTokenScopes.ConfigRead], null))?.Code);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, agent, [ApiTokenScopes.ConfigRead], null))?.Code);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, service, [AgentScopes.Read, AgentScopes.AdminHigh], null))?.Code);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, script, [AgentScopes.Read, AgentScopes.AdminHigh], null))?.Code);
        Assert.Contains("Make a new token", (await UpdateAsync(owner, agent, [AgentScopes.AdminHigh], null))!.Message);
        Assert.Equal("token.invalid-scopes", (await UpdateAsync(owner, service, [AgentScopes.Read, AgentScopes.LogbookWrite], null))?.Code);
        var external = await MakeAsync(owner, ApiToken.KindService, "external", AgentScopes.Read);
        Assert.Equal("token.invalid-ownerscope", (await UpdateAsync(owner, external, [AgentScopes.LogbookWrite], null))?.Code);
        var secret = await SetCodeAsync(owner);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        Assert.Null(await UpdateAsync(owner, service, [AgentScopes.LogbookWrite], null, Totp.Code(secret, step)));
        Assert.Equal(AgentScopes.LogbookWrite, (await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == service, Cancel))).Scopes);
    }

    [Fact]
    public async Task Network_restrictions_normalize_and_only_widening_needs_a_code()
    {
        var owner = await factory.AddUserAsync(Unique("owner"), GroupLevels.Admin);
        var token = await MakeAsync(owner, ApiToken.KindScript, null, [AgentScopes.Read], "192.0.2.0/24 2001:db8::/32");
        Assert.Equal("token.invalid-allowednetworks", (await UpdateAsync(owner, token, [AgentScopes.Read], "invalid"))?.Code);
        var tooMany = string.Join(' ', Enumerable.Range(1, 11).Select(i => $"192.0.2.{i}"));
        Assert.Equal("token.invalid-allowednetworks", (await UpdateAsync(owner, token, [AgentScopes.Read], tooMany))?.Code);
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read], "2001:db8::/32 192.0.2.8/32,192.0.2.8/32"));
        var row = await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == token, Cancel));
        Assert.Equal("2001:db8::/32 192.0.2.8/32", row.AllowedNetworks);
        Assert.Equal("token.update-needs-2fa", (await UpdateAsync(owner, token, [AgentScopes.Read], null))?.Code);
        var secret = await SetCodeAsync(owner);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read], "192.0.2.0/24 2001:db8::/32", Totp.Code(secret, step)));
        Assert.Equal("token.update-code", (await UpdateAsync(owner, token, [AgentScopes.Read], null, Totp.Code(secret, step)))?.Code);
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read], null, Totp.Code(secret, step + 1)));
        Assert.Null((await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == token, Cancel))).AllowedNetworks);
        Assert.True(ApiTokensAdmin.NetworksWidened("192.0.2.0/24", "192.0.0.0/16"));
        Assert.False(ApiTokensAdmin.NetworksWidened("192.0.0.0/16", "192.0.2.0/24"));
        Assert.False(ApiTokensAdmin.NetworksWidened("192.0.2.0/24", "::ffff:192.0.2.0/120"));
        Assert.False(ApiTokensAdmin.NetworksWidened("192.0.2.0/25 192.0.2.128/25", "192.0.2.0/24"));
        Assert.False(ApiTokensAdmin.NetworksWidened("::/0", "192.0.2.0/24"));
        Assert.True(ApiTokensAdmin.NetworksWidened("192.0.2.0/24", "::/0"));
        Assert.True(ApiTokensAdmin.NetworksWidened("192.0.2.0/24", "198.51.100.0/24"));
        Assert.Contains(await factory.AuditAsync(ApiTokensAdmin.UpdateAction), a => a.Detail!.Contains("to anywhere", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Narrowing_to_ineligible_scopes_turns_trust_off_and_audits_it()
    {
        var owner = await factory.AddUserAsync(Unique("owner"), GroupLevels.Admin);
        var token = await MakeAsync(owner, ApiToken.KindService, "rigging", AgentScopes.ConfigPlan, AgentScopes.Read);
        await factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == token).ExecuteUpdateAsync(s => s.SetProperty(t => t.TrustedSince, DateTime.UtcNow), Cancel));
        Assert.Null(await UpdateAsync(owner, token, [AgentScopes.Read], null));
        Assert.Null((await factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == token, Cancel))).TrustedSince);
        var audit = Assert.Single(await factory.AuditAsync(ApiTokensAdmin.UpdateAction), a => a.Detail!.StartsWith($"API token {token} ", StringComparison.Ordinal));
        Assert.Contains("apply without approval off", audit.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(await factory.AuditAsync(ApiTokensAdmin.WidenedAction), a => a.Detail == $"API token {token}");
    }

    [Fact]
    public async Task Widening_alert_uses_fixed_words_not_the_tokens_name()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var raised = new List<SecurityAlert>();
        var scan = new ScanContext(scope.ServiceProvider.GetRequiredService<HomePortDb>(), new SecurityAlertSettings(), new FailedSignInCounter(), raised.Add, new SecurityAlertState());
        await AuditAlerts.ClassifyAsync(scan, new AuditEntry { Action = ApiTokensAdmin.WidenedAction, Detail = "API token 123 'token-chosen secret'", Username = "alex", Time = DateTime.UtcNow }, Cancel);
        var alert = Assert.Single(raised);
        Assert.Equal(SecurityEvent.ProtectionOff, alert.Event);
        Assert.True(alert.Always);
        Assert.DoesNotContain("token-chosen secret", alert.Text, StringComparison.Ordinal);
        Assert.Contains("more permissions or allowed it from more networks", alert.Text, StringComparison.Ordinal);
    }

    private async Task<int> MakeAsync(User owner, string kind, string? ownerScope, params string[] scopes) =>
        await MakeAsync(owner, kind, ownerScope, scopes, null);

    private async Task<int> MakeAsync(User owner, string kind, string? ownerScope, string[] scopes, string? networks)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null));
        var request = new ApiTokensAdmin.TokenRequest(Unique("token"), 10, scopes) { Kind = kind, AgentName = "service", OwnerScope = ownerScope, AllowedNetworks = networks };
        var (created, error) = await ApiTokensAdmin.CreateAsync(call, request, Cancel);
        Assert.Null(error);
        return created!.Id;
    }

    private async Task<AdminError?> UpdateAsync(User owner, int id, string[] scopes, string? networks, string? code = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null));
        return await ApiTokensAdmin.UpdateAsync(call, id, scopes, networks, code, Cancel);
    }

    private async Task<string> SetCodeAsync(User owner)
    {
        var secret = Totp.NewSecret();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), secret, Cancel);
        return secret;
    }
}
