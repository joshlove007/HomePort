using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Announcements;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed partial class AnnouncementTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    public async Task Signed_in_people_see_active_announcements_for_everyone_and_for_their_own_group()
    {
        await AddAsync("Everyone now");
        await AddAsync("Users only", groups: [GroupLevels.User]);
        await AddAsync("Power users only", groups: [GroupLevels.PowerUser]);
        await AddAsync("Starts tomorrow", starts: Now.AddDays(1));
        await AddAsync("Ended yesterday", starts: Now.AddDays(-3), ends: Now.AddDays(-1));
        await AddAsync("Showing until tomorrow", starts: Now.AddDays(-1), ends: Now.AddDays(1));
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("target-user", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("Everyone now", html, StringComparison.Ordinal);
        Assert.Contains("Users only", html, StringComparison.Ordinal);
        Assert.Contains("Showing until tomorrow", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Power users only", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Starts tomorrow", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Ended yesterday", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Critical_announcements_come_first()
    {
        await AddAsync("Order info");
        await AddAsync("Order critical", severity: AnnouncementSeverity.Critical);
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("order-user", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.True(html.IndexOf("Order critical", StringComparison.Ordinal) < html.IndexOf("Order info", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_closed_announcement_stays_closed_for_that_person_only()
    {
        var id = await AddAsync("Close me");
        using var closer = await factory.SignedInClientAsync(await factory.AddUserAsync("closer", GroupLevels.User));
        using var other = await factory.SignedInClientAsync(await factory.AddUserAsync("not-closer", GroupLevels.User));
        var page = await closer.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        using var response = await PostDismissAsync(closer, id, page, fetch: true);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain("Close me", await closer.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
        Assert.Contains("Close me", await other.GetStringAsync(new Uri("/", UriKind.Relative), Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closing_without_script_goes_back_to_the_page_and_never_to_another_site()
    {
        var first = await AddAsync("Close without script");
        var second = await AddAsync("Close with a bad return");
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("noscript-closer", GroupLevels.User));
        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        using var back = await PostDismissAsync(client, first, page, fetch: false, returnTo: "/tab/plex?x=1");
        using var offsite = await PostDismissAsync(client, second, page, fetch: false, returnTo: "//evil.example/");

        Assert.Equal("/tab/plex?x=1", back.Headers.Location?.OriginalString);
        Assert.Equal("/", offsite.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Announcements_nobody_may_close_cant_be_closed_and_closing_needs_the_antiforgery_token()
    {
        var fixedId = await AddAsync("Cannot close", dismissible: false);
        var closable = await AddAsync("Needs a token");
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("token-closer", GroupLevels.User));
        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        using var refused = await PostDismissAsync(client, fixedId, page, fetch: true);
        using var noToken = await client.PostAsync(new Uri(AnnouncementEndpoints.DismissPath(closable), UriKind.Relative),
            new FormUrlEncodedContent([]), Cancel);
        var after = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Contains("Cannot close", after, StringComparison.Ordinal);
        Assert.Contains("Needs a token", after, StringComparison.Ordinal);
        Assert.DoesNotContain(AnnouncementEndpoints.DismissPath(fixedId), after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_public_announcements_for_everyone_show_on_the_sign_in_page()
    {
        await AddAsync("Public notice", isPublic: true);
        await AddAsync("Members notice");
        // Only reachable by writing the row directly; the rules refuse it.
        await AddAsync("Public but for one group", groups: [GroupLevels.User], isPublic: true);
        using var client = factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);

        Assert.Contains("Public notice", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Members notice", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Public but for one group", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-dismiss", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Markup_in_an_announcement_shows_as_text()
    {
        await AddAsync("<script>alert('title')</script>",
            text: "<img src=x onerror=alert(1)> **bold** [click](javascript:alert(2)) [ok](https://example.com/a?b=1&c=\"2\")");
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("xss-reader", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"javascript", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html, StringComparison.Ordinal);
        Assert.Contains("<strong>bold</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.com/a?b=1&amp;c=%222%22\" target=\"_blank\" rel=\"noopener noreferrer\">ok</a>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("**a** and *b* and _c_", "<p><strong>a</strong> and <em>b</em> and <em>c</em></p>")]
    [InlineData("`<b>`", "<p><code>&lt;b&gt;</code></p>")]
    [InlineData("one\ntwo\n\n- x\n- [home](/tab/a)", "<p>one<br>two</p><ul><li>x</li><li><a href=\"/tab/a\">home</a></li></ul>")]
    [InlineData("[x](//evil.example) [y](data:text/html,hi)", "<p>[x](//evil.example) [y](data:text/html,hi)</p>")]
    [InlineData("snake_case_name stays", "<p>snake_case_name stays</p>")]
    public void Markdown_lite_renders_only_its_own_tags(string text, string html) => Assert.Equal(html, AnnouncementText.ToHtml(text));

    [Fact]
    public async Task Only_admins_manage_announcements_and_every_change_is_audited()
    {
        var admin = await factory.AddUserAsync("announce-admin", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("announce-coadmin", GroupLevels.CoAdmin);
        var adminCaller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var coAdminCaller = new CurrentUser(coAdmin.Id, coAdmin.Username, GroupLevels.CoAdmin, null);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var time = TimeProvider.System;

        var (_, refused) = await AnnouncementRules.SaveAsync(db, coAdminCaller, time, null, new AnnouncementDraft { Title = "Co-admin's" }, Cancel);
        var (id, created) = await AnnouncementRules.SaveAsync(db, adminCaller, time, null,
            new AnnouncementDraft { Title = "Audited", Severity = AnnouncementSeverity.Warning, GroupIds = [GroupLevels.User] }, Cancel);
        var (_, changed) = await AnnouncementRules.SaveAsync(db, adminCaller, time, id,
            new AnnouncementDraft { Title = "Audited again", Severity = AnnouncementSeverity.Warning, GroupIds = [GroupLevels.User] }, Cancel);
        var deleteRefused = await AnnouncementRules.DeleteAsync(db, coAdminCaller, time, id, Cancel);
        var deleted = await AnnouncementRules.DeleteAsync(db, adminCaller, time, id, Cancel);

        Assert.Equal(StatusCodes.Status403Forbidden, refused?.Status);
        Assert.Null(created);
        Assert.Null(changed);
        Assert.Equal(StatusCodes.Status403Forbidden, deleteRefused?.Status);
        Assert.Null(deleted);
        Assert.False(await db.Announcements.AnyAsync(a => a.Title == "Co-admin's", Cancel));
        var audit = await db.AuditLog.AsNoTracking().Where(a => a.UserId == admin.Id).OrderBy(a => a.Id).Select(a => new { a.Action, a.Detail }).ToListAsync(Cancel);
        Assert.Equal(["announcement.create", "announcement.update", "announcement.delete"], audit.Select(a => a.Action));
        Assert.Contains("for group 4", audit[0].Detail, StringComparison.Ordinal);
        Assert.StartsWith($"Announcement {id} 'Audited again': title;", audit[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_page_is_for_admins_only()
    {
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("page-coadmin", GroupLevels.CoAdmin));
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("page-admin", GroupLevels.Admin));

        using var denied = await coAdmin.GetAsync(new Uri("/admin/announcements", UriKind.Relative), Cancel);
        using var allowed = await admin.GetAsync(new Uri("/admin/announcements", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Theory]
    [InlineData("", false, null, "Give the announcement a title.")]
    [InlineData("Fine", true, GroupLevels.User, "Only an announcement for everyone can show on the sign-in page.")]
    [InlineData("Fine", false, 42, "One of the chosen groups doesn't exist any more. Choose again.")]
    public async Task Drafts_that_make_no_sense_are_refused(string title, bool isPublic, int? group, string message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var draft = new AnnouncementDraft { Title = title, Public = isPublic, GroupIds = group is { } g ? [g] : [] };

        Assert.Equal(message, (await AnnouncementRules.CheckAsync(db, draft, Cancel))?.Message);
        Assert.Equal("The end has to be after the start.",
            (await AnnouncementRules.CheckAsync(db, new AnnouncementDraft { Title = "x", Starts = Now, Ends = Now.AddHours(-1) }, Cancel))?.Message);
    }

    private async Task<int> AddAsync(
        string title, string text = "", AnnouncementSeverity severity = AnnouncementSeverity.Info, DateTime? starts = null, DateTime? ends = null,
        List<int>? groups = null, bool isPublic = false, bool dismissible = true)
    {
        var announcement = new Announcement
        {
            Title = title,
            Text = text,
            Severity = severity,
            Starts = starts,
            Ends = ends,
            GroupIds = groups ?? [],
            Public = isPublic,
            Dismissible = dismissible,
            Created = Now,
            Updated = Now,
        };
        await factory.UpdateAsync(async db =>
        {
            db.Announcements.Add(announcement);
            await db.SaveChangesAsync(Cancel);
        });
        return announcement.Id;
    }

    private static async Task<HttpResponseMessage> PostDismissAsync(HttpClient client, int id, string page, bool fetch, string returnTo = "/")
    {
        var token = WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups[1].Value);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AnnouncementEndpoints.DismissPath(id), UriKind.Relative))
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), new(AnnouncementEndpoints.ReturnField, returnTo)]),
        };
        if (fetch)
        {
            request.Headers.Add(AnnouncementEndpoints.FetchHeader, "1");
        }

        return await client.SendAsync(request, Cancel);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
