using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Announcements;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    [Fact]
    public async Task Deleting_a_group_takes_it_out_of_announcements_and_never_hands_them_to_the_next_group_with_its_id()
    {
        using var own = new HomePortFactory();
        await own.UpdateAsync(async db =>
        {
            db.Groups.AddRange(new OwnWaters.Identity.Group { Id = 5, Name = "Family" }, new OwnWaters.Identity.Group { Id = 6, Name = "Friends" });
            await db.SaveChangesAsync(Cancel);
        });
        var onlyFriends = await AddAsync(own, "For friends only", [6]);
        var both = await AddAsync(own, "For family and friends", [5, 6]);
        var family = await AddAsync(own, "For family", [5]);
        using var coAdmin = await own.SignedInClientAsync(await own.AddUserAsync("group-deleter", GroupLevels.CoAdmin));

        using var deleted = await coAdmin.DeleteAsync(new Uri("/api/v2/groups/6", UriKind.Relative), Cancel);
        // The next custom group gets the free id 6 again.
        await own.UpdateAsync(async db =>
        {
            db.Groups.Add(new OwnWaters.Identity.Group { Id = 6, Name = "Newcomers" });
            await db.SaveChangesAsync(Cancel);
        });
        using var newcomer = await own.SignedInClientAsync(await own.AddUserAsync("newcomer", 6));
        var html = await newcomer.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.DoesNotContain("For friends only", html, StringComparison.Ordinal);
        Assert.DoesNotContain("For family and friends", html, StringComparison.Ordinal);
        await own.UpdateAsync(async db =>
        {
            var left = await db.Announcements.AsNoTracking().ToDictionaryAsync(a => a.Id, a => a.GroupIds, Cancel);
            Assert.False(left.ContainsKey(onlyFriends));
            Assert.Equal(5, Assert.Single(left[both]));
            Assert.Equal(5, Assert.Single(left[family]));
            var audit = await db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("announcement.")).Select(a => a.Action + " " + a.Detail).ToListAsync(Cancel);
            Assert.Contains($"announcement.delete Announcement {onlyFriends} 'For friends only'; its only group, 6, was deleted", audit);
            Assert.Contains($"announcement.update Announcement {both} 'For family and friends': groups; group 6 was deleted", audit);
        });
    }

    [Fact]
    public async Task A_failed_close_only_counts_when_the_close_was_stored_meanwhile()
    {
        var gone = await AddAsync("Deleted while closing");
        var twice = await AddAsync("Closed in two tabs");
        var user = await factory.AddUserAsync("racing-closer", GroupLevels.User);
        var caller = new CurrentUser(user.Id, user.Username, GroupLevels.User, null);

        // The announcement disappears just before the dismissal is written: that failure must reach the browser.
        await using (var db = DatabaseWith(new BeforeSaving($"DELETE FROM Announcements WHERE Id = {gone}")))
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => AnnouncementRules.DismissAsync(db, caller, gone, DateTime.UtcNow, Cancel));
        }

        // Another tab stores the same dismissal first: closed either way.
        await using (var db = DatabaseWith(new BeforeSaving(
            $"INSERT INTO AnnouncementDismissals (AnnouncementId, UserId, Time) VALUES ({twice}, {user.Id}, '2026-12-19 12:00:00')")))
        {
            Assert.True(await AnnouncementRules.DismissAsync(db, caller, twice, DateTime.UtcNow, Cancel));
        }
    }

    [Fact]
    public async Task A_start_typed_in_the_editor_is_kept_shows_as_scheduled_and_waits_for_its_start()
    {
        using var own = new HomePortFactory();
        var admin = await own.AddUserAsync("schedule-admin", GroupLevels.Admin);
        var zone = HomePort.Web.Components.Admin.BrowserTimeZone.From(null, -360).Zone;
        var start = DateTime.UtcNow.AddDays(3);
        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Utc);
        // What the browser's datetime-local input holds for that moment in UTC-06:00.
        var typed = start.AddHours(-6).ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        Assert.Null(AnnouncementTimes.TryParse(typed, zone, out var starts));
        Assert.Equal(start, starts);
        Assert.Equal(typed, AnnouncementTimes.Format(starts, zone));
        await own.UpdateAsync(async db =>
        {
            var (_, error) = await AnnouncementRules.SaveAsync(db, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null), TimeProvider.System, null,
                new AnnouncementDraft { Title = "Audiobookshelf next week", Starts = starts }, Cancel);
            Assert.Null(error);
            var saved = await db.Announcements.AsNoTracking().SingleAsync(a => a.Title == "Audiobookshelf next week", Cancel);
            Assert.Equal(start, saved.Starts);

            var reader = new CurrentUser(admin.Id, admin.Username, GroupLevels.User, null);
            Assert.Empty(await AnnouncementRules.ForCallerAsync(db, reader, start.AddMinutes(-1), Cancel));
            Assert.Single(await AnnouncementRules.ForCallerAsync(db, reader, start.AddMinutes(1), Cancel));
        });
        using var adminClient = await own.SignedInClientAsync(admin);
        using var userClient = await own.SignedInClientAsync(await own.AddUserAsync("schedule-reader", GroupLevels.User));

        var adminPage = await adminClient.GetStringAsync(new Uri("/admin/announcements", UriKind.Relative), Cancel);
        var portal = await userClient.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Contains("Audiobookshelf next week", adminPage, StringComparison.Ordinal);
        Assert.Contains("Scheduled", adminPage, StringComparison.Ordinal);
        // The column headings are hidden from screen readers, so the count says what it is.
        Assert.Contains("<span class=\"hp-visually-hidden\">Closed by </span>0 people", adminPage, StringComparison.Ordinal);
        // The status badge, not the Ctrl K entry "Showing apps inside HomePort".
        Assert.DoesNotMatch(@">\s*Showing\s*<", adminPage);
        Assert.DoesNotContain("Audiobookshelf next week", portal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-12-31T22:00", "2027-01-01T04:00:00")]
    [InlineData("2026-12-31T22:00:30", "2027-01-01T04:00:30")]
    [InlineData(" ", null)]
    public void The_editor_reads_the_inputs_own_format_exactly(string typed, string? utc)
    {
        var zone = HomePort.Web.Components.Admin.BrowserTimeZone.From(null, -360).Zone;

        Assert.Null(AnnouncementTimes.TryParse(typed, zone, out var parsed));
        Assert.Equal(utc, parsed?.ToString("s", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("31/12/2026 22:00")]
    [InlineData("12/31/2026 10:00 PM")]
    [InlineData("2026-12-31")]
    [InlineData("2026-12-31T25:00")]
    public void Anything_else_is_an_error_not_an_empty_time(string typed)
    {
        Assert.NotNull(AnnouncementTimes.TryParse(typed, TimeZoneInfo.Utc, out var parsed));
        Assert.Null(parsed);
    }

    [Fact]
    public void A_time_the_clocks_skip_is_refused()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

        Assert.Contains("clocks change", AnnouncementTimes.TryParse("2027-03-28T01:30", london, out _), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-10-25T00:30:00")]
    [InlineData("2026-10-25T01:30:00")]
    public void A_time_in_the_repeated_hour_stays_put_when_its_text_is_unchanged(string stored)
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var original = DateTime.SpecifyKind(DateTime.Parse(stored, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var text = AnnouncementTimes.Format(original, london);

        var read = AnnouncementTimes.Read(text, london, null, original);

        Assert.Equal("2026-10-25T01:30", text);
        Assert.Null(read.Error);
        Assert.Equal(original, read.Utc);
    }

    [Fact]
    public void An_edited_time_in_the_repeated_hour_asks_which_unless_the_original_was_in_that_hour()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var secondOneThirty = new DateTime(2026, 10, 25, 1, 30, 0, DateTimeKind.Utc);

        var unasked = AnnouncementTimes.Read("2026-10-25T01:15", london, null, new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc));
        var first = AnnouncementTimes.Read("2026-10-25T01:15", london, TimeSpan.FromHours(1));
        var second = AnnouncementTimes.Read("2026-10-25T01:15", london, TimeSpan.Zero);
        var likeOriginal = AnnouncementTimes.Read("2026-10-25T01:45", london, null, secondOneThirty);

        Assert.Equal(AnnouncementTimes.Twice, unasked.Error);
        Assert.Null(unasked.Utc);
        Assert.Equal([TimeSpan.FromHours(1), TimeSpan.Zero], unasked.Choices);
        Assert.Equal(new DateTime(2026, 10, 25, 0, 15, 0, DateTimeKind.Utc), first.Utc);
        Assert.Equal(new DateTime(2026, 10, 25, 1, 15, 0, DateTimeKind.Utc), second.Utc);
        Assert.Equal(new DateTime(2026, 10, 25, 1, 45, 0, DateTimeKind.Utc), likeOriginal.Utc);
        Assert.Equal(TimeSpan.Zero, likeOriginal.Offset);
    }

    [Fact]
    public void Choosing_the_other_occurrence_of_an_unchanged_repeated_time_moves_it()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var first = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);

        var other = AnnouncementTimes.Read("2026-10-25T01:30", london, TimeSpan.Zero, first);
        var same = AnnouncementTimes.Read("2026-10-25T01:30", london, TimeSpan.FromHours(1), first);

        Assert.Equal(new DateTime(2026, 10, 25, 1, 30, 0, DateTimeKind.Utc), other.Utc);
        Assert.Equal(TimeSpan.Zero, other.Offset);
        Assert.Equal(first, same.Utc);

        // Stored with seconds (the field only shows minutes): the other occurrence keeps them.
        var withSeconds = first.AddSeconds(45);
        Assert.Equal(new DateTime(2026, 10, 25, 1, 30, 45, DateTimeKind.Utc), AnnouncementTimes.Read("2026-10-25T01:30", london, TimeSpan.Zero, withSeconds).Utc);
        Assert.Equal(withSeconds, AnnouncementTimes.Read("2026-10-25T01:30", london, TimeSpan.FromHours(1), withSeconds.AddHours(1)).Utc);
    }

    [Fact]
    public void The_original_offset_only_settles_a_time_in_its_own_repeated_hour()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var lastYear = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);

        var nextYear = AnnouncementTimes.Read("2027-10-31T01:30", london, null, lastYear);

        Assert.Equal(AnnouncementTimes.Twice, nextYear.Error);
        Assert.Null(nextYear.Utc);
    }

    [Fact]
    public void The_phone_line_follows_the_clock()
    {
        var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        var announcement = new Announcement { Title = "Later", Starts = now.AddHours(2), Created = now, Updated = now };

        var before = HomePort.Web.Components.Admin.AnnouncementsPage.Summary(announcement, "Everyone signed in", now, TimeZoneInfo.Utc);
        var after = HomePort.Web.Components.Admin.AnnouncementsPage.Summary(announcement, "Everyone signed in", now.AddHours(3), TimeZoneInfo.Utc);
        var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "Components", "Admin", "AnnouncementsPage.razor"));

        Assert.Equal("Everyone signed in · Scheduled · starts in 2 hours", before);
        Assert.Equal("Everyone signed in · Showing · no end", after);
        // The page's clock moves on with BrowserZone's minute tick, and lets go of it when the page closes.
        Assert.Contains("_ticking.Ticked += Tick;", page, StringComparison.Ordinal);
        Assert.Contains("_ticking.Ticked -= Tick;", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_portal_bar_sits_in_the_content_column_with_a_chip_for_the_others()
    {
        using var own = new HomePortFactory();
        await AddAsync(own, "Bar first", []);
        await AddAsync(own, "Bar second", []);
        await AddAsync(own, "Bar third", []);
        using var client = await own.SignedInClientAsync(await own.AddUserAsync("bar-reader", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        var column = html.IndexOf("class=\"hp-column\"", StringComparison.Ordinal);
        var bar = html.IndexOf("hp-announcements-bar", StringComparison.Ordinal);
        var main = html.IndexOf("id=\"hp-main\"", StringComparison.Ordinal);
        Assert.True(column >= 0 && column < bar && bar < main);
        Assert.Contains("aria-label=\"2 more announcements\"", html, StringComparison.Ordinal);
        Assert.Single(ToggleChip().Matches(html));
        // It scrolls once open, so the keyboard can reach it (the script drops the stop while it doesn't scroll).
        Assert.Contains("aria-label=\"Announcements\" data-hp-announcements=\"bar\" tabindex=\"0\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Plain words.", "Plain words.")]
    [InlineData("Expect **buffering** until the [status page](https://example.com) says `green`.", "Expect buffering until the status page says green.")]
    [InlineData("one\ntwo\n\n- x\n- [bad](javascript:alert(1))", "one two x [bad](javascript:alert(1))")]
    public void The_one_line_view_drops_the_markup(string text, string plain) => Assert.Equal(plain, AnnouncementText.ToPlain(text));

    [Fact]
    public void The_editor_waits_while_a_save_runs_and_only_closes_the_draft_it_saved()
    {
        var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "Components", "Admin", "AnnouncementsPage.razor"));

        Assert.Contains("<MudForm Disabled=\"_busy\">", page, StringComparison.Ordinal);
        Assert.Contains("OnClick=\"@(() => OpenEdit(row.Announcement, row.Dismissed))\" Disabled=\"_busy\"", page, StringComparison.Ordinal);
        Assert.Contains("OnClick=\"OpenNew\" Disabled=\"@(_form is not null || _busy)\"", page, StringComparison.Ordinal);
        Assert.Contains("if (error is null && ReferenceEquals(_form, form))", page, StringComparison.Ordinal);
        // A double click can't save twice: busy is set before the first await (asking the browser about the times).
        var save = page[page.IndexOf("private async Task SaveAsync()", StringComparison.Ordinal)..page.IndexOf("private async Task DeleteAsync(", StringComparison.Ordinal)];
        Assert.Contains("if (_busy || _form is not { } form)", save, StringComparison.Ordinal);
        Assert.True(save.IndexOf("_busy = true;", StringComparison.Ordinal) < save.IndexOf("await CheckUnfinishedAsync()", StringComparison.Ordinal));
        Assert.Equal(1, save.Split("_busy = false;").Length - 1);
        Assert.True(save.IndexOf("finally", StringComparison.Ordinal) < save.IndexOf("_busy = false;", StringComparison.Ordinal));
        // Without the browser's answer about half-typed times, nothing is saved.
        var check = save.IndexOf("if (!await CheckUnfinishedAsync())", StringComparison.Ordinal);
        var read = save.IndexOf("var times = Read(form);", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < read);
        Assert.Contains("nothing was saved", save[check..read], StringComparison.Ordinal);
        Assert.Contains("return;", save[check..read], StringComparison.Ordinal);
    }

    [Fact]
    public void The_banner_script_only_removes_a_banner_on_the_endpoints_own_204()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "wwwroot", "js", "announcements.js"));

        Assert.Contains("redirect: 'manual'", script, StringComparison.Ordinal);
        Assert.Contains("if (response.status === 204) {", script, StringComparison.Ordinal);
        Assert.DoesNotContain("response.ok", script, StringComparison.Ordinal);
        // The sidebar narrows the bar without a window resize, so the bar's own size is watched too.
        Assert.Contains("new ResizeObserver(refresh).observe(section);", script, StringComparison.Ordinal);
    }

    private HomePortDb DatabaseWith(BeforeSaving interceptor) =>
        new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={factory.DatabasePath};Pooling=False").AddInterceptors(interceptor).Options);

    /// <summary>Runs one statement on a connection of its own right before the context saves, as another request would.</summary>
    private sealed class BeforeSaving(string sql) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var path = ((SqliteConnection)eventData.Context!.Database.GetDbConnection()).DataSource;
            await using var other = new SqliteConnection($"Data Source={path};Pooling=False");
            await other.OpenAsync(cancellationToken);
            await using var command = other.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }

    private static async Task<int> AddAsync(HomePortFactory target, string title, List<int> groups)
    {
        var announcement = new Announcement { Title = title, GroupIds = groups, Created = Now, Updated = Now };
        await target.UpdateAsync(async db =>
        {
            db.Announcements.Add(announcement);
            await db.SaveChangesAsync(Cancel);
        });
        return announcement.Id;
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

    [GeneratedRegex("data-hp-announcements-toggle(?![-\\w])")]
    private static partial Regex ToggleChip();
}
