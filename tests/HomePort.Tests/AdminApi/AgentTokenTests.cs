using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>Agent tokens: the preset's rules, admin:high with a two-factor code, and admin create-token.</summary>
public sealed class AgentTokenTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AgentTokenTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> CreateAsync(User owner, ApiTokensAdmin.TokenRequest request)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var call = Confirmed.Page(scope.ServiceProvider, owner);
        return await ApiTokensAdmin.CreateAsync(call, request, Cancel);
    }

    private static ApiTokensAdmin.TokenRequest Agent(int days, params string[] scopes) =>
        new(null, days, scopes) { Kind = ApiToken.KindAgent, AgentName = "Claude Code on my-pc" };

    [Fact]
    public void Ticking_admin_high_on_the_form_shows_one_day_and_unticking_it_gives_the_days_back()
    {
        var form = new ApiTokenForm(ApiTokensAdmin.AgentDefaultDays, AgentScopes.AgentDefaults);

        form.Toggle(AgentScopes.AdminHigh, on: true);
        var whileHigh = form.Days;
        form.Toggle(AgentScopes.AdminHigh, on: false);

        Assert.Equal(1, whileHigh);
        Assert.Equal(ApiTokensAdmin.AgentDefaultDays, form.Days);
        Assert.Equal(AgentScopes.AgentDefaults.Order(), form.Scopes.Order());
    }

    [Fact]
    public async Task An_agent_token_is_named_for_its_admin_and_kept_narrow_and_short()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);

        var (created, error) = await CreateAsync(owner, Agent(ApiTokensAdmin.AgentDefaultDays, AgentScopes.Read, AgentScopes.ConfigPlan));

        Assert.Null(error);
        Assert.Equal($"Claude Code on my-pc for {owner.Username}", created!.Name);
        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == created.Id, Cancel));
        Assert.Equal((ApiToken.KindAgent, "Claude Code on my-pc", "read config:plan"), (row.Kind, row.AgentName, row.Scopes));
        Assert.InRange(row.Expires - row.Created, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        var audit = (await _factory.AuditAsync("apitoken.create")).Single(a => a.Detail!.StartsWith($"API token {created.Id} ", StringComparison.Ordinal));
        Assert.Equal("ui", audit.Via);
        Assert.DoesNotContain(created.Token, audit.Detail, StringComparison.Ordinal);

        Assert.Equal("token.invalid-days", (await CreateAsync(owner, Agent(ApiTokensAdmin.AgentMaxDays + 1, AgentScopes.Read))).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(owner, Agent(1, ApiTokenScopes.Admin))).Error?.Code);
        Assert.Equal("token.invalid-agentname", (await CreateAsync(owner, Agent(1, AgentScopes.Read) with { AgentName = " " })).Error?.Code);
        Assert.Equal("token.invalid-allowednetworks", (await CreateAsync(owner, Agent(1, AgentScopes.Read) with { AllowedNetworks = "my lan" })).Error?.Code);
    }

    [Fact]
    public async Task Admin_high_needs_a_fresh_two_factor_code_and_ends_within_a_day()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var high = Agent(1, AgentScopes.Users, AgentScopes.AdminHigh);

        // Without two-factor sign-in there's no code to confirm with.
        Assert.Equal("token.high-needs-2fa", (await CreateAsync(owner, high with { TwoFactorCode = "123456" })).Error?.Code);

        var secret = Totp.NewSecret();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), secret, Cancel);
        }

        var code = Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));
        Assert.Equal("token.high-code", (await CreateAsync(owner, high with { TwoFactorCode = code == "000000" ? "111111" : "000000" })).Error?.Code);
        Assert.Equal("token.invalid-days", (await CreateAsync(owner, high with { Days = 2, TwoFactorCode = code })).Error?.Code);

        var (created, error) = await CreateAsync(owner, high with { TwoFactorCode = code });
        Assert.Null(error);
        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == created!.Id, Cancel));
        Assert.True(row.Expires - row.Created <= AgentScopes.HighMaxLifetime);
        var audit = (await _factory.AuditAsync(ApiTokensAdmin.HighAction)).Single(a => a.Detail!.Contains($"API token {created!.Id} ", StringComparison.Ordinal));
        Assert.StartsWith("HIGH RISK", audit.Detail, StringComparison.Ordinal);

        // The same code never works twice.
        Assert.Equal("token.high-code", (await CreateAsync(owner, high with { TwoFactorCode = code })).Error?.Code);

        // Never from the command line or the setup call, whatever they send.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var cli = await ApiTokensAdmin.CreateAsync(AdminCall.ForCommandLine(scope.ServiceProvider), high with { ForUser = owner.Username, TwoFactorCode = code }, Cancel);
            Assert.Equal("token.high-needs-page", cli.Error?.Code);
            var setup = new AdminCall(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null), AdminVia.SetupToken);
            Assert.Equal("token.high-needs-page", (await ApiTokensAdmin.CreateAsync(setup, high with { TwoFactorCode = code }, Cancel)).Error?.Code);
        }
    }

    [Fact]
    public async Task Changing_how_people_sign_in_is_only_for_a_scripts_token_given_on_the_page_with_a_second_step()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var script = new ApiTokensAdmin.TokenRequest("sign-in script", 30, [AgentScopes.Read, AgentScopes.SigninWrite]);

        // Not an agent's or a service's, and nobody without a second step.
        Assert.Equal("token.invalid-scopes", (await CreateAsync(owner, Agent(1, AgentScopes.SigninWrite))).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(owner,
            Agent(1, AgentScopes.SigninWrite) with { Kind = ApiToken.KindService, OwnerScope = "rigging" })).Error?.Code);
        Assert.Equal("token.high-needs-2fa", (await CreateAsync(owner, script)).Error?.Code);

        var secret = Totp.NewSecret();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), secret, Cancel);
        }

        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        // None of the codes around now.
        var near = Enumerable.Range(-5, 11).Select(away => Totp.Code(secret, step + away)).ToHashSet();
        var wrong = Enumerable.Range(0, 1_000_000).Select(i => i.ToString("D6", CultureInfo.InvariantCulture)).First(code => !near.Contains(code));
        Assert.Equal("token.high-code", (await CreateAsync(owner, script with { TwoFactorCode = wrong })).Error?.Code);

        // Never the command line or the setup call.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var code = Totp.Code(secret, step);
            Assert.Equal("token.high-needs-page",
                (await ApiTokensAdmin.CreateAsync(AdminCall.ForCommandLine(scope.ServiceProvider), script with { ForUser = owner.Username, TwoFactorCode = code }, Cancel)).Error?.Code);
            var setup = new AdminCall(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null), AdminVia.SetupToken);
            Assert.Equal("token.high-needs-page", (await ApiTokensAdmin.CreateAsync(setup, script with { TwoFactorCode = code }, Cancel)).Error?.Code);
        }

        // One code gives it and admin:high.
        var (created, error) = await CreateAsync(owner, script with { Days = 1, Scopes = [AgentScopes.Read, AgentScopes.SigninWrite, AgentScopes.AdminHigh], TwoFactorCode = Totp.Code(secret, step) });
        Assert.Null(error);
        Assert.Equal("read signin:write admin:high", (await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == created!.Id, Cancel))).Scopes);
    }

    [Fact]
    public void No_kind_of_token_gets_to_change_sign_in_by_default_and_only_a_scripts_works_with_it()
    {
        Assert.DoesNotContain(AgentScopes.SigninWrite, AgentScopes.AgentDefaults);
        Assert.DoesNotContain(AgentScopes.SigninWrite, AdminTokenCommand.ServiceDefaults);
        Assert.False(ApiTokenTrust.Eligible(ApiToken.KindScript, "rigging", [AgentScopes.SigninWrite]));
        string? Refusal(string kind) => ApiTokenAuth.SettingsRefusal(kind, AgentScopes.SigninWrite, null, false, DateTime.UtcNow.AddDays(1), null);
        Assert.Null(Refusal(ApiToken.KindScript));
        Assert.NotNull(Refusal(ApiToken.KindAgent));
        Assert.NotNull(Refusal(ApiToken.KindService));
    }

    [Fact]
    public async Task Extending_pushes_the_end_out_for_the_owner_only_and_never_past_the_kinds_life()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var other = await _factory.AddUserAsync(Unique("anna"), GroupLevels.Admin);
        var (created, _) = await CreateAsync(owner, Agent(2, AgentScopes.Read));

        Assert.Equal("token.extend-owner", (await ExtendAsync(other, created!.Id, 10))?.Code);
        Assert.Equal("token.invalid-days", (await ExtendAsync(owner, created.Id, ApiTokensAdmin.AgentMaxDays + 1))?.Code);
        Assert.Equal("token.invalid-days", (await ExtendAsync(owner, created.Id, 1))?.Code);
        Assert.Null(await ExtendAsync(owner, created.Id, ApiTokensAdmin.AgentMaxDays));

        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == created.Id, Cancel));
        Assert.InRange(row.Expires - DateTime.UtcNow, TimeSpan.FromDays(29), TimeSpan.FromDays(30));
        Assert.Contains(await _factory.AuditAsync("apitoken.extend"), a => a.Detail!.StartsWith($"API token {created.Id} ", StringComparison.Ordinal));

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await ApiTokenRules.RevokeAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(),
                new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null), TimeProvider.System, created.Id, Cancel);
        }

        Assert.Equal("token.ended", (await ExtendAsync(owner, created.Id, 5))?.Code);
    }

    [Fact]
    public async Task Extending_admin_high_needs_a_fresh_two_factor_code()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var secret = Totp.NewSecret();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(owner.Id), secret, Cancel);
        }

        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        var (created, _) = await CreateAsync(owner, Agent(1, AgentScopes.AdminHigh) with { TwoFactorCode = Totp.Code(secret, step) });
        // Short of a full day, so another day is later than now.
        await _factory.UpdateAsync(db => db.ApiTokens.Where(t => t.Id == created!.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Expires, DateTime.UtcNow.AddHours(1)), Cancel));

        Assert.Equal("token.invalid-days", (await ExtendAsync(owner, created!.Id, 2))?.Code);
        Assert.Equal("token.high-code", (await ExtendAsync(owner, created.Id, 1, Totp.Code(secret, step)))?.Code);
        Assert.Null(await ExtendAsync(owner, created.Id, 1, Totp.Code(secret, step + 1)));
        Assert.Single(await _factory.AuditAsync(ApiTokensAdmin.HighExtendAction), a => a.Detail!.Contains($"API token {created.Id} ", StringComparison.Ordinal));
    }

    private async Task<AdminError?> ExtendAsync(User owner, int id, int days, string? code = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var call = Confirmed.Page(scope.ServiceProvider, owner);
        return await ApiTokensAdmin.ExtendAsync(call, id, days, code, Cancel);
    }

    [Fact]
    public async Task Create_token_prints_only_the_token_defaults_to_plan_only_and_audits_the_command_line()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        var command = AdminCommands.Parse(["create-token", "--for", owner.Username, "--agent", "Claude Code on nas", "--days", "1"]);
        Assert.NotNull(command);

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(command, _factory.Services, TextReader.Null, output));

        var token = output.ToString().Trim();
        Assert.True(ApiTokenAuth.IsWellFormed(token));
        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.TokenHash == ApiToken.HashOf(token), Cancel));
        Assert.Equal(($"Claude Code on nas for {owner.Username}", "read config:plan", ApiToken.KindAgent), (row.Name, row.Scopes, row.Kind));
        var audit = (await _factory.AuditAsync("apitoken.create")).Single(a => a.Detail!.StartsWith($"API token {row.Id} ", StringComparison.Ordinal));
        Assert.Equal(("cli", "command line"), (audit.Via, audit.Username));
        Assert.DoesNotContain(token, audit.Detail, StringComparison.Ordinal);

        using var refused = new StringWriter();
        var high = AdminCommands.Parse(["create-token", "--for", owner.Username, "--agent", "x", "--scopes", "read,admin:high"])!;
        Assert.Equal(1, await AdminCommands.RunAsync(high, _factory.Services, TextReader.Null, refused));
        // A refusal goes to standard error: a script saving standard output never saves it as a token.
        Assert.Empty(refused.ToString());
        Assert.Null(AdminCommands.Parse(["create-token", "--agent", "x"]));
        Assert.Null(AdminCommands.Parse(["create-token", "--for", "alex", "--agent", "x", "--name", "y"]));
        Assert.Null(AdminCommands.Parse(["create-token", "--for", "alex", "--service", "Rigging on nas"]));

        using var serviceOutput = new StringWriter();
        var service = AdminCommands.Parse(["create-token", "--for", owner.Username, "--service", "Rigging on nas", "--owns", "rigging"])!;
        Assert.Equal(0, await AdminCommands.RunAsync(service, _factory.Services, TextReader.Null, serviceOutput));
        var serviceToken = serviceOutput.ToString().Trim();
        var serviceRow = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.TokenHash == ApiToken.HashOf(serviceToken), Cancel));
        Assert.Equal((ApiToken.KindService, "rigging", "read config:plan"), (serviceRow.Kind, serviceRow.OwnerScope, serviceRow.Scopes));
    }

    [Fact]
    public async Task Create_token_writes_a_file_only_its_owner_can_read()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        using var folder = new TempDirectory();
        var path = Path.Combine(folder.Path, "token");
        var command = AdminCommands.Parse(["create-token", "--for", owner.Username, "--name", "nas script", "--scopes", "read", "--out", path])!;

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(command, _factory.Services, TextReader.Null, output));

        var token = (await File.ReadAllTextAsync(path, Cancel)).Trim();
        Assert.True(ApiTokenAuth.IsWellFormed(token));
        Assert.DoesNotContain(token, output.ToString(), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        // An existing file is never overwritten.
        using var again = new StringWriter();
        Assert.Equal(1, await AdminCommands.RunAsync(command, _factory.Services, TextReader.Null, again));
        Assert.Equal(token, (await File.ReadAllTextAsync(path, Cancel)).Trim());

        // A path that isn't one is refused before any token is made, so none is left working that nobody has.
        var other = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        foreach (var bad in new[] { "", "bad\0name" })
        {
            var badOut = AdminCommands.Parse(["create-token", "--for", other.Username, "--name", "nas script", "--scopes", "read", "--out", bad])!;
            Assert.Equal(1, await AdminCommands.RunAsync(badOut, _factory.Services, TextReader.Null, TextWriter.Null));
        }

        Assert.False(await _factory.QueryAsync(db => db.ApiTokens.AnyAsync(t => t.UserId == other.Id && t.Revoked == null, Cancel)));
    }

    [Fact]
    public async Task A_script_token_can_have_scopes_of_both_apis()
    {
        var owner = await _factory.AddUserAsync(Unique("alex"), GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();

        var (created, error) = await Confirmed.TokenAsync(scope.ServiceProvider, owner, "nas", 30, [ApiTokenScopes.ConfigRead, AgentScopes.Read], Cancel);

        Assert.Null(error);
        Assert.Equal("config:read read", (await db.ApiTokens.SingleAsync(t => t.Id == created!.Id, Cancel)).Scopes);
    }
}
