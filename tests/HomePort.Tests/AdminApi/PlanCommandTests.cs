using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Plans;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

public sealed class PlanCommandTests : IDisposable
{
    private readonly HomePortFactory factory = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task The_server_command_confirms_and_applies_the_shown_hash()
    {
        var admin = await factory.AddUserAsync("plan-cli-admin", GroupLevels.Admin);
        var id = await PlanAsync(admin, false);
        using var refused = new StringWriter();
        Assert.Equal(1, await RunAsync(id, "n\n", refused, interactive: true));
        Assert.Equal(PlansAdmin.Pending, await StatusAsync(id));
        Assert.Equal(1, await RunAsync(id, "y\n", refused, interactive: false));
        Assert.Equal(PlansAdmin.Pending, await StatusAsync(id));
        using var output = new StringWriter();
        Assert.Equal(0, await RunAsync(id, "y\n", output, interactive: true));
        Assert.Equal(PlansAdmin.Applied, await StatusAsync(id));
        Assert.Contains("tab.delete", output.ToString(), StringComparison.Ordinal);
        var audit = await factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == "plan:" + id).Select(a => a.Action).ToListAsync(Ct));
        Assert.Contains("plan.apply", audit);
    }

    [Fact]
    public async Task A_high_plan_needs_a_current_code_from_the_chosen_admin()
    {
        var admin = await factory.AddUserAsync("plan-cli-high", GroupLevels.Admin);
        var secret = Totp.NewSecret();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), secret, Ct);
        }

        var id = await PlanAsync(admin, true);
        using var output = new StringWriter();
        Assert.Equal(1, await RunAsync(id, "y\nwrong\n", output, interactive: true));
        Assert.Equal(PlansAdmin.Pending, await StatusAsync(id));
        Assert.Equal(0, await RunAsync(id, "y\n" + Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow)) + "\n", output, interactive: true));
        Assert.Equal(PlansAdmin.Applied, await StatusAsync(id));
        Assert.Equal(admin.Id, await factory.QueryAsync(db => db.AgentPlans.Where(p => p.Id == id).Select(p => p.ApprovedByUserId).SingleAsync(Ct)));
    }

    private async Task<string> PlanAsync(User admin, bool high)
    {
        var tab = new Tab { Name = "plan-cli-tab", Url = "https://example.test/", Image = "x.png", Enabled = false, GroupId = GroupLevels.User };
        await factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Ct);
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(admin.Id, admin.Username, admin.GroupId, null));
        var (plan, error, _) = await PlansAdmin.CreateAsync(call, new PlanRequest
        {
            Steps = [new PlanStepRequest { Op = high ? PlanOps.TabUpdate : PlanOps.TabDelete, Id = tab.Id,
                Body = high ? JsonSerializer.SerializeToElement(new { enabled = true }) : null }],
        }, Ct);
        Assert.Null(error);
        return plan!.Id;
    }

    private async Task<int> RunAsync(string id, string input, TextWriter output, bool interactive)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await PlanCommand.RunAsync(scope.ServiceProvider, new AdminCommands.Command("approve-plan", Plan: id), new StringReader(input), output, interactive);
    }

    private Task<string> StatusAsync(string id) => factory.QueryAsync(db => db.AgentPlans.Where(p => p.Id == id).Select(p => p.Status).SingleAsync(Ct));
}
