using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>A new email address for an Admin: one entry for the alerts, and a message to the old address, whoever saved it.</summary>
public sealed class AdminEmailChangesTests(SelfServiceFixture fixture) : IClassFixture<SelfServiceFixture>
{
    private const string Subject = "Your HomePort email address was changed";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(GroupLevels.Admin, true)]
    [InlineData(GroupLevels.CoAdmin, true)]
    [InlineData(GroupLevels.User, false)]
    public async Task The_old_address_of_an_admin_hears_of_a_change_on_the_users_page(int level, bool told)
    {
        await fixture.UseMailAsync();
        var name = $"moved-{level}";
        var user = await fixture.AddUserAsync(name, null, level, $"{name}-old@example.test", u => u.OtherEmails = $"{name}-other@example.test");
        var actor = await fixture.AddUserAsync($"mover-{level}", null, GroupLevels.Admin);

        // Other capitals are the same address.
        await SaveAsync(actor, user.Id, $"{name.ToUpperInvariant()}-old@example.test");
        await SaveAsync(actor, user.Id, $"{name}-new@example.test");

        var entries = await EntriesAsync(user.Id);
        if (!told)
        {
            Assert.Empty(entries);
            await MarkAsync(name);
            Assert.DoesNotContain(fixture.Smtp.Messages, m => m.Subject == Subject && m.Body.Contains($"\"{name}\"", StringComparison.Ordinal));
            return;
        }

        var entry = Assert.Single(entries);
        Assert.Equal((actor.Id, actor.Username), (entry.UserId, entry.Username));
        Assert.DoesNotContain("@", entry.Detail, StringComparison.Ordinal);
        var mail = await fixture.Smtp.WaitForAsync(m => m.Subject == Subject && m.Body.Contains($"\"{name}\"", StringComparison.Ordinal));
        Assert.Equal($"{name}-old@example.test", mail.To, ignoreCase: true);
        Assert.DoesNotContain("-new@", mail.Body, StringComparison.Ordinal);
        await MarkAsync(name);
        Assert.Single(fixture.Smtp.Messages, m => m.Subject == Subject && m.Body.Contains($"\"{name}\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_change_that_is_rolled_back_tells_nobody()
    {
        await fixture.UseMailAsync();
        var user = await fixture.AddUserAsync("not-moved", null, GroupLevels.Admin, "not-moved-old@example.test");
        await fixture.Factory.UpdateAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).Email = "not-moved-new@example.test";
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        });

        Assert.Empty(await EntriesAsync(user.Id));
        await MarkAsync("not-moved");
        Assert.DoesNotContain(fixture.Smtp.Messages, m => m.To == "not-moved-old@example.test");
    }

    [Fact]
    public async Task A_save_that_failed_leaves_one_entry_once_it_works()
    {
        var user = await fixture.AddUserAsync("tried-twice", null, GroupLevels.Admin, "tried-twice-old@example.test");
        await fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).Email = "tried-twice-new@example.test";
            // Two of the same user name can't be saved.
            var twin = new User { Username = user.Username };
            db.Users.Add(twin);
            await Assert.ThrowsAnyAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
            db.Entry(twin).State = EntityState.Detached;
            await db.SaveChangesAsync(Ct);
        });

        Assert.Single(await EntriesAsync(user.Id));
    }

    private Task SaveAsync(User actor, int id, string email) => fixture.Factory.UpdateAsync(async db =>
    {
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Ct);
        var form = UserForm.From(user);
        form.Email = email;
        Assert.Null(await AdminWrite.RunAsync(db, () => UserFormSave.UpdateAsync(
            db, fixture.Factory.Services.GetRequiredService<MailOutbox>(), new CurrentUser(actor.Id, actor.Username, actor.GroupId, null), id, form, TimeProvider.System, Ct), Ct));
    });

    private Task<List<AuditEntry>> EntriesAsync(int id) => fixture.Factory.QueryAsync(db =>
        db.AuditLog.AsNoTracking().Where(a => a.Action == AdminEmailChanges.Action && a.Detail!.StartsWith($"User {id} '")).ToListAsync(Ct));

    // Everything queued before it has gone out when this arrives.
    private async Task MarkAsync(string name)
    {
        var to = $"{name}-marker@example.test";
        fixture.Factory.Services.GetRequiredService<MailOutbox>().TryQueue((services, ct) => services.GetRequiredService<Mailer>().SendAsync(new(to, "marker", "marker"), ct));
        await fixture.Smtp.WaitForAsync(m => m.To == to);
    }
}
