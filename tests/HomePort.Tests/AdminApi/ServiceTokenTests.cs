using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>
/// Service tokens (Rigging): they only change their own owner's items, and a token that can plan but not apply never
/// gets a plan applied without a person's approval.
/// </summary>
public sealed class ServiceTokenTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public ServiceTokenTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static ApiTokensAdmin.TokenRequest Service(string? owns, params string[] scopes) =>
        new(null, ApiTokensAdmin.ServiceDefaultDays, scopes) { Kind = ApiToken.KindService, AgentName = "Rigging on nas", OwnerScope = owns };

    /// <summary>The <see cref="AdminCall"/> an admin API request with this token gets.</summary>
    private static AdminCall? CallFor(AsyncServiceScope scope, string? ownerScope, params string[] scopes)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = AgentAuth.PrincipalFor(new ApiTokenAuth.Caller(41, "Rigging on nas for josh", scopes) { OwnerId = 1, OwnerName = "josh", Kind = ApiToken.KindService, OwnerScope = ownerScope }),
        };
        return AgentAuth.CallFor(http);
    }

    [Fact]
    public async Task A_service_token_is_named_for_its_admin_and_must_say_whose_items_it_changes()
    {
        var owner = await _factory.AddUserAsync(Unique("josh"), GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var page = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null));

        var (created, error) = await ApiTokensAdmin.CreateAsync(page, Service("rigging", AgentScopes.Read, AgentScopes.ConfigPlan), Cancel);

        Assert.Null(error);
        Assert.Equal($"Rigging on nas for {owner.Username}", created!.Name);
        var row = await _factory.QueryAsync(db => db.ApiTokens.SingleAsync(t => t.Id == created.Id, Cancel));
        Assert.Equal((ApiToken.KindService, "rigging"), (row.Kind, row.OwnerScope));

        Assert.Equal("token.invalid-ownerscope", (await ApiTokensAdmin.CreateAsync(page, Service(null, AgentScopes.Read), Cancel)).Error?.Code);
        Assert.Equal("token.invalid-ownerscope", (await ApiTokensAdmin.CreateAsync(page, Service("homeport", AgentScopes.Read), Cancel)).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await ApiTokensAdmin.CreateAsync(page, Service("rigging", AgentScopes.AdminHigh), Cancel)).Error?.Code);
    }

    [Fact]
    public async Task An_owner_limited_token_only_changes_its_owners_items()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        var rigging = CallFor(scope, "rigging", AgentScopes.Read, AgentScopes.ConfigPlan)!;
        Assert.Equal(ItemOwner.Rigging, rigging.OwnerScope);
        Assert.Null(rigging.MayChange(ItemOwner.Rigging));
        Assert.Equal("owner.not-yours", rigging.MayChange(ItemOwner.HomePort)?.Code);
        Assert.Equal("owner.not-yours", rigging.MayChange(ItemOwner.External)?.Code);
        Assert.Equal(ItemOwner.Rigging, rigging.OwnerForNew);

        var unlimited = CallFor(scope, null, AgentScopes.ConfigApply)!;
        Assert.Null(unlimited.MayChange(ItemOwner.Rigging));
        Assert.Equal(ItemOwner.HomePort, unlimited.OwnerForNew);

        // A limit HomePort can't read never turns into no limit.
        Assert.Null(CallFor(scope, "everyone", AgentScopes.ConfigApply));
    }

    [Fact]
    public async Task A_plan_from_a_plan_only_token_always_needs_a_person_and_no_token_approves()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var planOnly = CallFor(scope, "rigging", AgentScopes.Read, AgentScopes.ConfigPlan)!;
        var applier = CallFor(scope, null, AgentScopes.ConfigPlan, AgentScopes.ConfigApply, AgentScopes.AdminHigh)!;
        var person = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(1, "josh", GroupLevels.Admin, "s"));

        var tabsOnly = PlanRules.New(planOnly, "pl_1", "hash", AdminRisk.Normal, TimeSpan.FromHours(1));
        Assert.True(tabsOnly.PlanOnly);
        Assert.True(tabsOnly.NeedsApproval);
        Assert.Equal((41, "api:41"), (tabsOnly.CreatedByTokenId, tabsOnly.CreatedVia));

        Assert.False(PlanRules.New(applier, "pl_2", "hash", AdminRisk.Normal, TimeSpan.FromHours(1)).NeedsApproval);
        Assert.True(PlanRules.New(applier, "pl_3", "hash", AdminRisk.High, TimeSpan.FromHours(1)).NeedsApproval);

        Assert.False(planOnly.MayApprove);
        Assert.False(applier.MayApprove);
        Assert.True(person.MayApprove);
        Assert.True(AdminCall.ForCommandLine(scope.ServiceProvider).MayApprove);
        Assert.False(new AdminCall(scope.ServiceProvider, new CurrentUser(1, "josh", GroupLevels.Admin, null), AdminVia.SetupToken).MayApprove);
        Assert.False(new AdminCall(scope.ServiceProvider, new CurrentUser(1, "josh", GroupLevels.Admin, "s"), new AdminVia(AdminVia.Api)).MayApprove);
    }

    [Fact]
    public async Task SHIP_can_own_items_of_its_own()
    {
        var owner = await _factory.AddUserAsync(Unique("josh"), GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var page = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null));
        Assert.Null((await ApiTokensAdmin.CreateAsync(page, Service("ship", AgentScopes.Read), Cancel)).Error);
        var ship = CallFor(scope, "ship", AgentScopes.Read)!;
        Assert.Null(ship.MayChange(ItemOwner.Ship));
        Assert.Equal("owner.not-yours", ship.MayChange(ItemOwner.Rigging)?.Code);

        var reference = Unique("ship");
        await _factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = reference + ".example.test", BackendUrl = "http://10.0.0.7:8080", Owner = ItemOwner.Ship, OwnerRef = reference });
            await db.SaveChangesAsync(Cancel);
        });

        Assert.Equal(ItemOwner.Ship, await _factory.QueryAsync(db => db.GatedApps.Where(a => a.OwnerRef == reference).Select(a => a.Owner).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task Tabs_and_gated_apps_belong_to_homeport_unless_said()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = Unique("app") + ".example.test", BackendUrl = "http://10.0.0.5:8080" });
            db.GatedApps.Add(new GatedApp { Host = Unique("rig") + ".example.test", BackendUrl = "http://10.0.0.6:8080", Owner = ItemOwner.Rigging, OwnerRef = "app-42" });
            await db.SaveChangesAsync(Cancel);
        });

        var stored = await _factory.QueryAsync(db => db.Database
            .SqlQueryRaw<string>("SELECT Owner AS Value FROM GatedApps WHERE OwnerRef IS NULL OR OwnerRef = 'app-42' ORDER BY Id DESC LIMIT 2")
            .ToListAsync(Cancel));
        Assert.Equal(["rigging", "homeport"], stored);
        Assert.Equal(ItemOwner.Rigging, await _factory.QueryAsync(db => db.GatedApps.Where(a => a.OwnerRef == "app-42").Select(a => a.Owner).SingleAsync(Cancel)));
    }
}
