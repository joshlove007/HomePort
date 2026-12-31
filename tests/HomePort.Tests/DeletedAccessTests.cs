using System.Net;
using HomePort.Data;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Deleting an account or a group takes it out of the apps that let it in, in the running gate too.</summary>
public sealed class DeletedAccessTests
{
    private const string Host = "vault.example.test";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Apps_forget_a_deleted_account_and_a_deleted_group()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("remover", GroupLevels.Admin));
        var dana = await factory.AddUserAsync("dana", GroupLevels.User);
        var eve = await factory.AddUserAsync("eve", GroupLevels.User);
        await factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 6, Name = "Friends" });
            db.GatedApps.Add(new GatedApp { Host = Host, BackendUrl = "http://192.0.2.1", MinGroupId = GroupLevels.Admin, AllowedUserIds = [dana.Id, eve.Id], AllowedGroupIds = [6, GroupLevels.PowerUser] });
            await db.SaveChangesAsync(Cancel);
        });
        var gate = factory.Services.GetRequiredService<GateConfig>();
        await gate.ReloadAsync(Cancel);
        Assert.Equal([GroupLevels.PowerUser, 6], gate.MatchForwardAuth(Host)!.AllowedGroupIds.Order());

        using var user = await admin.DeleteAsync(new Uri($"/api/v2/users/{dana.Id}", UriKind.Relative), Cancel);
        using var group = await admin.DeleteAsync(new Uri("/api/v2/groups/6", UriKind.Relative), Cancel);

        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NoContent), (user.StatusCode, group.StatusCode));
        await factory.UpdateAsync(async db =>
        {
            var app = await db.GatedApps.SingleAsync(Cancel);
            Assert.Equal([eve.Id], app.AllowedUserIds);
            Assert.Equal([GroupLevels.PowerUser], app.AllowedGroupIds);
        });
        await using var scope = factory.Services.CreateAsyncScope();
        await gate.CheckExternalAsync(scope.ServiceProvider, Cancel);
        Assert.Equal([GroupLevels.PowerUser], gate.MatchForwardAuth(Host)!.AllowedGroupIds);
    }
}
