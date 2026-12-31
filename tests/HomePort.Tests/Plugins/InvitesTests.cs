using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.SelfService;
using HomePort.Web.Auth;
using HomePort.Web.Plugins.Invites;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Plugins;

/// <summary>The Invites plugin: codes, who may make them, redeeming, limits, the email and the page.</summary>
public sealed partial class InvitesTests : IClassFixture<SelfServiceFixture>
{
    private const string Password = "Brand-new-horse-1";
    private const string Path = "/api/v2/plugins/invites";

    private readonly SelfServiceFixture _fixture;

    public InvitesTests(SelfServiceFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Codes_are_random_shown_once_and_stored_only_as_a_hash()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);

        var first = await CompatCalls.PostAsync(admin, Path, new { username = "Pat" });
        var second = await CompatCalls.PostAsync(admin, Path, new { username = "Sam" });
        var list = await CompatCalls.GetAsync(admin, Path);

        first.AssertSuccess("Invite created");
        var code = first.Data.GetProperty("code").GetString()!;
        Assert.Matches(CodePattern(), code);
        Assert.NotEqual(code, second.Data.GetProperty("code").GetString());
        var row = await _fixture.Factory.QueryAsync(db => db.Invites.SingleAsync(i => i.Id == first.Data.GetProperty("id").GetInt32(), Cancel));
        Assert.Equal(Invite.HashOf(code), row.CodeHash);
        Assert.DoesNotContain(Invite.Normalize(code), row.CodeHash, StringComparison.OrdinalIgnoreCase);
        Assert.All(list.Data.EnumerateArray(), invite => Assert.Null(invite.GetProperty("code").GetString()));
        Assert.All(await _fixture.Factory.AuditAsync("invite.create"), entry => Assert.DoesNotContain(Invite.Normalize(code), Invite.Normalize(entry.Detail ?? string.Empty), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Redeeming_creates_an_untrusted_account_in_the_invite_group_until_it_is_used_up()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var code = await CreateAsync(admin, new { group_id = GroupLevels.PowerUser, uses = 2 });
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        var verified = await SendAsync(guest, ip, HttpMethod.Get, $"{Path}/{code}");
        var one = await RedeemAsync(guest, ip, code, "invited-one", "invited-one@example.test");
        // Codes are read without dashes and in any case.
        var two = await RedeemAsync(guest, ip, Invite.Normalize(code).ToLowerInvariant(), "invited-two", "invited-two@example.test");
        var three = await RedeemAsync(guest, ip, code, "invited-three", "invited-three@example.test");

        verified.AssertSuccess("Invite code is valid");
        one.AssertSuccess("Account created");
        two.AssertSuccess("Account created");
        three.AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        var user = await _fixture.Factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == "invited-one", Cancel));
        Assert.Equal(GroupLevels.PowerUser, user.GroupId);
        Assert.Equal(Registration.AuthSource, user.AuthSource);
        Assert.False(user.IdentifiersTrusted);
        Assert.True(LocalPasswords.Verify(user, Password, out _));
        var invite = await _fixture.Factory.QueryAsync(db => db.Invites.SingleAsync(i => i.CodeHash == Invite.HashOf(code), Cancel));
        Assert.Equal((2, "invited-two"), (invite.UseCount, invite.LastUsedBy));
        Assert.Contains(await _fixture.Factory.AuditAsync("invite.redeem"), a => a.UserId == user.Id);
        Assert.NotEmpty(await _fixture.Factory.AuditAsync("invite.redeem-rejected"));
    }

    [Fact]
    public async Task Expired_codes_and_taken_names_are_refused_without_using_the_invite()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var expired = await CreateAsync(admin, new { days = 1 });
        await _fixture.Factory.UpdateAsync(db => db.Invites.Where(i => i.CodeHash == Invite.HashOf(expired))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Expires, DateTime.UtcNow.AddMinutes(-1)), Cancel));
        var code = await CreateAsync(admin, new { });
        var taken = await _fixture.AddUserAsync(CompatCalls.Unique("taken"), Password);
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        var late = await RedeemAsync(guest, ip, expired, "too-late", "too-late@example.test");
        var clash = await RedeemAsync(guest, ip, code, taken.Username, "clash@example.test");
        var weak = await RedeemAsync(guest, ip, code, "weak-password", "weak@example.test", password: "short");

        late.AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        clash.AssertError(HttpStatusCode.Conflict, "Username taken");
        weak.AssertError(HttpStatusCode.UnprocessableEntity, "Password is too short or too long");
        Assert.Equal(0, await _fixture.Factory.QueryAsync(db => db.Invites.Where(i => i.CodeHash == Invite.HashOf(code)).Select(i => i.UseCount).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task Invites_never_make_admins_co_admins_or_guests()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);

        foreach (var group in new[] { GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.Guest, GroupLevels.AnySignedIn })
        {
            (await CompatCalls.PostAsync(admin, Path, new { group_id = group })).AssertError(HttpStatusCode.UnprocessableEntity, "Choose a group below Co-Admin for the new account");
        }

        // Even a row changed behind HomePort's back can't make one.
        var code = await CreateAsync(admin, new { });
        await _fixture.Factory.UpdateAsync(db => db.Invites.Where(i => i.CodeHash == Invite.HashOf(code))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.GroupId, GroupLevels.CoAdmin), Cancel));
        using var guest = _fixture.Factory.AnonymousClient();
        (await RedeemAsync(guest, SigninFixture.NewIp(), code, "would-be-coadmin", "would-be@example.test"))
            .AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        Assert.False(await _fixture.Factory.QueryAsync(db => db.Users.AnyAsync(u => u.Username == "would-be-coadmin", Cancel)));
    }

    [Fact]
    public async Task People_below_co_admin_manage_only_their_own_invites_within_the_limits()
    {
        await UseAsync(new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.User, MaximumInvites = 1 });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var adminsCode = await CreateAsync(admin, new { });
        using var user = await SignInAsync(GroupLevels.User);
        using var guest = _fixture.Factory.AnonymousClient();

        var above = await CompatCalls.PostAsync(user, Path, new { group_id = GroupLevels.PowerUser });
        var own = await CompatCalls.PostAsync(user, Path, new { group_id = GroupLevels.User });
        var tooMany = await CompatCalls.PostAsync(user, Path, new { });
        var list = await CompatCalls.GetAsync(user, Path);
        var notTheirs = await CompatCalls.DeleteAsync(user, $"{Path}/{adminsCode}");
        var notAllowed = await CompatCalls.DeleteAsync(user, $"{Path}/{own.Data.GetProperty("id").GetInt32()}");
        var guestList = await CompatCalls.GetAsync(guest, Path);
        await UseAsync(new InvitesSettings { Enabled = true, ManageGroupId = GroupLevels.User, MaximumInvites = 1, AllowDelete = true });
        var deleted = await CompatCalls.DeleteAsync(user, $"{Path}/{own.Data.GetProperty("id").GetInt32()}");

        above.AssertError(HttpStatusCode.UnprocessableEntity, "Choose a group below Co-Admin for the new account");
        own.AssertSuccess("Invite created");
        tooMany.AssertError(HttpStatusCode.Conflict, "You can have 1 unused invites at a time");
        Assert.Equal([own.Data.GetProperty("id").GetInt32()], list.Data.EnumerateArray().Select(i => i.GetProperty("id").GetInt32()));
        notTheirs.AssertError(HttpStatusCode.NotFound, "Invite not found");
        notAllowed.AssertError(HttpStatusCode.Forbidden, "You can't delete this invite");
        guestList.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        deleted.AssertSuccess(null, HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task While_the_plugin_is_off_nothing_is_made_or_redeemed()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var code = await CreateAsync(admin, new { });
        await UseAsync(new InvitesSettings());
        using var guest = _fixture.Factory.AnonymousClient();
        var before = await _fixture.Factory.QueryAsync(db => db.Invites.CountAsync(Cancel));

        var create = await CompatCalls.PostAsync(admin, Path, new { });
        var redeem = await RedeemAsync(guest, SigninFixture.NewIp(), code, "while-off", "while-off@example.test");
        var page = await SelfServiceFixture.GetPageAsync(guest, SigninFixture.NewIp(), InviteRules.RedeemPath);

        create.AssertSuccess(null);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, create.Data.ValueKind);
        redeem.AssertSuccess(null);
        Assert.Equal(before, await _fixture.Factory.QueryAsync(db => db.Invites.CountAsync(Cancel)));
        Assert.False(await _fixture.Factory.QueryAsync(db => db.Users.AnyAsync(u => u.Username == "while-off", Cancel)));
        Assert.Contains("Invites can't be used here right now.", page, StringComparison.Ordinal);
    }

    [Fact]
    public void The_new_invite_form_shows_one_use_while_an_address_is_filled_in()
    {
        var form = new InviteForm { Uses = 3 };

        form.Email = "one-person@example.test";
        var withEmail = form.Uses;
        form.Uses = 5;
        var stillOne = form.Uses;
        form.Email = "  ";

        Assert.Equal((1, 1), (withEmail, stillOne));
        Assert.Equal(3, form.Uses);
    }

    [Fact]
    public async Task An_invite_for_an_email_address_is_single_use()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);

        var several = await CompatCalls.PostAsync(admin, Path, new { email = "one-person@example.test", uses = 3, sendEmail = false });
        var once = await CompatCalls.PostAsync(admin, Path, new { email = "one-person@example.test", uses = 1, sendEmail = false });
        var open = await CompatCalls.PostAsync(admin, Path, new { uses = 3 });

        several.AssertError(HttpStatusCode.UnprocessableEntity, "An invite for an email address works once. Leave the address out to let it make more accounts");
        once.AssertSuccess("Invite created");
        open.AssertSuccess("Invite created");
    }

    [Fact]
    public async Task Rejected_code_checks_are_audited_with_the_address_and_never_the_code()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        var verify = await SendAsync(guest, ip, HttpMethod.Get, $"{Path}/WRONG-CODE-AAAA");
        var page = await SelfServiceFixture.GetPageAsync(guest, ip, $"{InviteRules.RedeemPath}?code=WRONG-CODE-BBBB");
        var entries = (await _fixture.Factory.AuditAsync("invite.redeem-rejected")).Where(a => a.Detail!.EndsWith($"ip={ip}", StringComparison.Ordinal)).ToList();

        verify.AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        Assert.Contains("That invite code isn't valid.", page, StringComparison.Ordinal);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.DoesNotContain("WRONG", entry.Detail, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Attempts_are_limited_per_address()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        for (var attempt = 0; attempt < InviteRules.AttemptsPerAddress; attempt++)
        {
            (await SendAsync(guest, ip, HttpMethod.Get, $"{Path}/WRONG-CODE-{attempt:00}")).AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        }

        (await SendAsync(guest, ip, HttpMethod.Get, $"{Path}/WRONG-CODE-XX")).AssertError(HttpStatusCode.TooManyRequests, "Too many attempts. Try again later");
        // Refused by the limit before the lookup: no audit entry past the limit either.
        Assert.Equal(InviteRules.AttemptsPerAddress,
            (await _fixture.Factory.AuditAsync("invite.redeem-rejected")).Count(a => a.Detail!.EndsWith($"ip={ip}", StringComparison.Ordinal)));
        (await SendAsync(guest, SigninFixture.NewIp(), HttpMethod.Get, $"{Path}/WRONG-CODE-XX")).AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
    }

    [Fact]
    public async Task An_emailed_invite_opens_the_page_and_gives_its_address_to_the_account()
    {
        await _fixture.UseMailAsync();
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var to = $"{CompatCalls.Unique("invitee")}@example.test";

        var created = await CompatCalls.PostAsync(admin, Path, new { username = "Robin", email = to });
        var mail = await _fixture.Smtp.WaitForAsync(m => m.To == to);
        var link = LinkPattern().Match(mail.Body).Groups[1].Value;
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var page = await SelfServiceFixture.GetPageAsync(guest, ip, new Uri(link).PathAndQuery);
        var done = await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(guest, ip, InviteRules.RedeemPath, "invite",
            [("Code", created.Data.GetProperty("code").GetString()!), ("Username", "robin-invited"), ("Email", "someone-else@example.test"),
             ("Password", Password), ("Confirm", Password)]));

        created.AssertSuccess("Invite created");
        Assert.Contains("Hello Robin,", mail.Body, StringComparison.Ordinal);
        Assert.StartsWith($"{SelfServiceFixture.PortalUrl}{InviteRules.RedeemPath}?code=", link, StringComparison.Ordinal);
        Assert.Contains($"value=\"{created.Data.GetProperty("code").GetString()}\"", page, StringComparison.Ordinal);
        Assert.Contains($"value=\"{to}\"", page, StringComparison.Ordinal);
        Assert.Contains("Account created", done, StringComparison.Ordinal);
        Assert.Equal(to, await _fixture.Factory.QueryAsync(db => db.Users.Where(u => u.Username == "robin-invited").Select(u => u.Email).SingleAsync(Cancel)));
    }

    [Fact]
    public async Task An_invite_without_an_address_asks_for_none_and_takes_one_that_is_given()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var code = await CreateAsync(admin, new { uses = 2 });
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var without = CompatCalls.Unique("no-mail");

        var page = await SelfServiceFixture.GetPageAsync(guest, ip, $"{InviteRules.RedeemPath}?code={code}");
        var wrong = await PostAsync(CompatCalls.Unique("bad-mail"), "not an address");
        var done = await PostAsync(without, " ");

        Assert.DoesNotMatch("<input id=\"invite-email\"[^>]* required", page);
        Assert.Contains("Email (optional)", page, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address, or leave it empty.", wrong, StringComparison.Ordinal);
        Assert.Contains("Account created", done, StringComparison.Ordinal);
        var user = await _fixture.Factory.QueryAsync(db => db.Users.SingleAsync(u => u.Username == without, Cancel));
        Assert.Equal((null, null, GroupLevels.User), (user.Email, user.Image, user.GroupId));

        async Task<string> PostAsync(string username, string email) =>
            await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(guest, ip, InviteRules.RedeemPath, "invite",
                [("Code", code), ("Username", username), ("Email", email), ("Password", Password), ("Confirm", Password)]));
    }

    /// <summary>Without a working code the answer is the same for a name or address that has an account and one that hasn't.</summary>
    [Fact]
    public async Task Without_a_code_nobody_learns_whether_an_account_exists()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        var taken = await _fixture.Factory.AddUserAsync(CompatCalls.Unique("known"), GroupLevels.User);
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        var known = await RedeemAsync(guest, ip, "ABCD-EFGH-JKLM", taken.Username, "known@example.test");
        var unknown = await RedeemAsync(guest, ip, "ABCD-EFGH-JKLM", CompatCalls.Unique("nobody"), string.Empty);

        known.AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
        unknown.AssertError(HttpStatusCode.NotFound, "Invite code is invalid");
    }

    [Fact]
    public async Task The_sign_in_page_links_to_the_invite_page_while_invites_can_be_used()
    {
        using var guest = _fixture.Factory.AnonymousClient();

        await UseAsync(new InvitesSettings());
        var off = await SelfServiceFixture.GetPageAsync(guest, SigninFixture.NewIp(), "/signin?local=1");
        await UseAsync(new InvitesSettings { Enabled = true });
        var on = await SelfServiceFixture.GetPageAsync(guest, SigninFixture.NewIp(), "/signin?local=1");

        Assert.DoesNotContain(InviteRules.RedeemPath, off, StringComparison.Ordinal);
        Assert.Matches($"<a href=\"{InviteRules.RedeemPath}\"[^>]*>Have an invite code\\?</a>", on);
    }

    /// <summary>
    /// A browser posts <c>Origin: null</c> from a page with <c>Referrer-Policy: no-referrer</c>, and the form refuses
    /// that. So the page's own policy decides which Origin this sends.
    /// </summary>
    [Fact]
    public async Task The_page_lets_a_browser_send_its_own_form()
    {
        await UseAsync(new InvitesSettings { Enabled = true });
        using var admin = await SignInAsync(GroupLevels.Admin);
        var code = await CreateAsync(admin, new { });
        using var guest = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();
        var username = CompatCalls.Unique("browser");
        var path = $"{InviteRules.RedeemPath}?code={code}";

        using var get = await guest.GetAsync(new Uri(path, UriKind.Relative), Cancel);
        var policy = get.Headers.GetValues("Referrer-Policy").Single();
        guest.DefaultRequestHeaders.Add("Origin", policy == "no-referrer" ? "null" : guest.BaseAddress!.GetLeftPart(UriPartial.Authority));
        guest.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
        var done = await SelfServiceFixture.TextAsync(await SelfServiceFixture.PostPageAsync(guest, ip, InviteRules.RedeemPath, "invite",
            [("Code", code), ("Username", username), ("Email", $"{username}@example.test"), ("Password", Password), ("Confirm", Password)]));

        Assert.Equal("same-origin", policy);
        Assert.Contains("Account created", done, StringComparison.Ordinal);
    }

    private Task UseAsync(InvitesSettings settings) => _fixture.Signin.SaveAsync(InvitesSettings.Section, settings);

    private async Task<HttpClient> SignInAsync(int group) =>
        await _fixture.Factory.SignedInClientAsync(await _fixture.Factory.AddUserAsync(CompatCalls.Unique($"inv{group}"), group));

    private static async Task<string> CreateAsync(HttpClient client, object body)
    {
        var created = await CompatCalls.PostAsync(client, Path, body);
        created.AssertSuccess("Invite created");
        return created.Data.GetProperty("code").GetString()!;
    }

    private static Task<CompatResult> RedeemAsync(HttpClient client, string ip, string code, string username, string email, string password = Password) =>
        SendAsync(client, ip, HttpMethod.Post, $"{Path}/{Uri.EscapeDataString(code)}", new { username, email, password });

    private static Task<CompatResult> SendAsync(HttpClient client, string ip, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        return CompatCalls.SendAsync(client, request);
    }

    [GeneratedRegex("^[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{4}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"(https://\S+\?code=\S+)")]
    private static partial Regex LinkPattern();
}
