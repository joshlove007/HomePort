using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

public sealed class AuditTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    // For what's pruned: entries from a year before Now are from before HomePort, so they have no real date (UndatedEntries).
    private static readonly DateTime Later = Now.AddYears(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData(null, "")]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("-2", "'-2")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\t=x", "'\t=x")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=HYPERLINK(\"x\",\"y\")", "\"'=HYPERLINK(\"\"x\"\",\"\"y\"\")\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    public void Csv_cells_are_quoted_and_never_start_a_formula(string? value, string expected) =>
        Assert.Equal(expected, AuditCsv.Cell(value));

    [Theory]
    [InlineData("password=Hunter2-very-secret", "Hunter2-very-secret")]
    [InlineData("apiKey: \"abc def\"", "abc def")]
    [InlineData("token=x1", "x1")]
    [InlineData("Authorization: Bearer abcdefgh12345678", "abcdefgh12345678")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "dXNlcjpwYXNz")]
    [InlineData("called with Bearer Zm9vYmFyYmF6", "Zm9vYmFyYmF6")]
    [InlineData("X-Api-Key: plexkey9Q", "plexkey9Q")]
    [InlineData("GET /api/v2/tabs?apikey=Zx9-secret-77&user=bob", "Zx9-secret-77")]
    [InlineData("https://sonarr.test/api?access_token=tok3n&page=2", "tok3n")]
    [InlineData("{\"password\":\"hunter2\",\"user\":\"bob\"}", "hunter2")]
    [InlineData("{\"client_secret\": \"cl1ent-s3cret\"}", "cl1ent-s3cret")]
    [InlineData("Cookie: session=abcdef1", "abcdef1")]
    [InlineData("https://admin:pa55word@nas.example.test/", "pa55word")]
    [InlineData("https://:pa55word@nas.example.test/", "pa55word")]
    [InlineData("ldap.bindPassword=Short7!Key", "Short7!Key")]
    [InlineData("clientSecret=a.b!c9", "a.b!c9")]
    [InlineData("apiKey=x!y", "x!y")]
    [InlineData("plexToken: t0k!", "t0k!")]
    [InlineData("fallbackPassword=Pw!1", "Pw!1")]
    [InlineData("{\"plexToken\":\"q1!\"}", "q1!")]
    [InlineData("PLEX_TOKEN=zz!", "zz!")]
    [InlineData("Cookie: theme=dark; sid=a8L0p9", "a8L0p9")]
    [InlineData("Cookie: theme=dark; sid=a8L0p9", "theme=dark")]
    [InlineData("upstream said Set-Cookie: sid=x9Q; Path=/; HttpOnly", "x9Q")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl", "c2lnbmF0dXJl")]
    [InlineData("key 0123456789abcdef0123456789abcdef", "0123456789abcdef")]
    [InlineData("3f2b8c1e-7d4a-4e5f-9a6b-1c2d3e4f5a6b", "7d4a-4e5f")]
    [InlineData("password=Xy7'q9Lm!zz", "q9Lm")]
    [InlineData("token=ab}cd9Lm", "cd9Lm")]
    [InlineData("password=Xy7\"q9Lm", "q9Lm")]
    [InlineData("password='q9Lm!zz", "q9Lm")]
    [InlineData("token=\"hunter2", "hunter2")]
    [InlineData("password=\"Xy7 more", "Xy7")]
    [InlineData("key=\"a\"b9", "b9")]
    [InlineData("login failed (password=\"correct horse battery\")", "horse")]
    [InlineData("password='my pass phrase'.", "pass phrase")]
    [InlineData("[token=\"x y z\"]", "y z")]
    [InlineData("{\"detail\":\"password='a b c'\"}", "b c")]
    [InlineData("password=\"correct horse battery", "horse")]
    [InlineData("password=\"correct horse battery", "battery")]
    [InlineData("{\"password\":\"first\\\" horse battery\"}", "horse")]
    [InlineData("{\"password\":\"first\\\" horse battery\"}", "battery")]
    public void Secret_looking_values_are_masked(string value, string secret)
    {
        var redacted = AuditRedaction.Redact(value);

        Assert.True(AuditRedaction.LooksSecret(value));
        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains(AuditRedaction.Mask, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("User 5 'bob': email, password")]
    [InlineData("method=password ip=10.20.0.1")]
    [InlineData("Signed in with entra")]
    [InlineData("12 tab(s)")]
    [InlineData("the stored TOTP secret can't be decrypted; an admin must reset two-factor sign-in")]
    [InlineData("Tab 3 'Auth': url, name")]
    [InlineData("User 7 'Plex Token': email, password")]
    [InlineData("Category 2 'API Key': name")]
    [InlineData("monkey=banana")]
    [InlineData("Tab 4 'Plex': passwordHint")]
    public void Ordinary_details_are_left_alone(string value) => Assert.Equal(value, AuditRedaction.Redact(value));

    [Fact]
    public void A_restores_number_is_left_out_instead_of_masked_as_if_it_were_a_secret()
    {
        Assert.Equal("Restore: archive made 2026-12-30 10:00 UTC", AuditRedaction.Redact("Restore 0123456789abcdef0123456789abcdef: archive made 2026-12-30 10:00 UTC"));
        Assert.Equal("Number ***", AuditRedaction.Redact("Number 0123456789abcdef0123456789abcdef"));
    }

    [Fact]
    public void Csv_rows_mask_secrets_and_name_the_result()
    {
        var row = AuditCsv.Row(new AuditEntry { Time = Now, UserId = 7, Username = "=bob", Action = "signin.failed", Detail = "token=abc123, ip=10.0.0.1", Via = "api:12" });

        Assert.Equal("2026-12-18T12:00:00Z,7,'=bob,signin.failed,failure,\"token=***, ip=10.0.0.1\",api:12", row);
    }

    [Fact]
    public async Task Filters_by_time_user_action_and_result()
    {
        using var factory = new HomePortFactory();
        var bob = await factory.AddUserAsync("bob", GroupLevels.User);
        await SeedAsync(factory,
            Entry(-40, bob.Id, "bob", "signin.ok"),
            Entry(-3, bob.Id, "bob", "signin.failed"),
            Entry(-2, null, "bob", "user.create"),
            Entry(-2, null, null, "signin.failed"),
            Entry(-1, 99, "gone", "tab.update"),
            Entry(0, bob.Id, "bob", "signin.directory-refused"));

        Assert.Equal(6, await CountAsync(factory, AuditFilter.None));
        Assert.Equal(4, await CountAsync(factory, AuditFilter.Create(Day(-3), Day(-1), null, null, AuditResult.Any)));
        Assert.Equal(4, await CountAsync(factory, AuditFilter.Create(null, null, "BOB", null, AuditResult.Any)));
        Assert.Equal(1, await CountAsync(factory, AuditFilter.Create(null, null, "gone", null, AuditResult.Any)));
        Assert.Equal(4, await CountAsync(factory, AuditFilter.Create(null, null, null, " signin. ", AuditResult.Any)));
        Assert.Equal(0, await CountAsync(factory, AuditFilter.Create(null, null, null, "signin.z", AuditResult.Any)));
        Assert.Equal(3, await CountAsync(factory, AuditFilter.Create(null, null, null, null, AuditResult.Failure)));
        Assert.Equal(3, await CountAsync(factory, AuditFilter.Create(null, null, null, null, AuditResult.Success)));
        Assert.Equal(2, await CountAsync(factory, AuditFilter.Create(Day(-5), null, "bob", "signin.", AuditResult.Failure)));
    }

    [Fact]
    public async Task A_user_filter_shows_a_deleted_namesake_and_the_current_account()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.Users.Add(new User { Id = 9, Username = "bob", GroupId = GroupLevels.User, Created = Now });
            await db.SaveChangesAsync(Cancel);
        });
        await SeedAsync(factory,
            Entry(-30, 3, "bob", "signin.ok"),
            Entry(-29, 3, "Bob", "user.delete"),
            Entry(-2, 9, "robert", "signin.ok"),
            Entry(-1, 9, "bob", "user.update"),
            Entry(0, 4, "alice", "signin.ok"));

        var (rows, total) = await PageAsync(factory, AuditFilter.Create(null, null, "bob", null, AuditResult.Any), 1);

        Assert.Equal(4, total);
        Assert.Equal([9, 9, 3, 3], rows.Select(a => a.UserId));
    }

    [Fact]
    public async Task The_user_filter_looks_entries_up_by_index()
    {
        using var factory = new HomePortFactory();
        await factory.AddUserAsync("bob", GroupLevels.User);

        foreach (var name in new[] { "BOB", "nobody" })
        {
            var plan = await factory.QueryAsync(async db => await PlanAsync(db, await AuditFilter.Create(null, null, name, null, AuditResult.Any).ApplyAsync(db, Cancel)));

            Assert.DoesNotContain(plan, step => step.StartsWith("SCAN ", StringComparison.Ordinal));
            Assert.Contains(plan, step => step.Contains("IX_AuditLog_Username_Time", StringComparison.Ordinal));
            if (name == "BOB")
            {
                Assert.Contains(plan, step => step.Contains("IX_AuditLog_UserId_Time", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task Prune_batches_seek_the_time_index_in_its_own_order()
    {
        using var factory = new HomePortFactory();

        var plan = await factory.QueryAsync(db => PlanAsync(db, AuditRetention.PruneBatch(db, Later, 0)));

        Assert.True(plan.Any(step => step.StartsWith("SEARCH ", StringComparison.Ordinal) && step.Contains("IX_AuditLog_Time (Time<?)", StringComparison.Ordinal)), string.Join(" | ", plan));
        Assert.DoesNotContain(plan, step => step.StartsWith("SCAN ", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    private static async Task<List<string>> PlanAsync(HomePortDb db, IQueryable<AuditEntry> query)
    {
        await using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        await db.Database.OpenConnectionAsync(Cancel);
        var steps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        while (await reader.ReadAsync(Cancel))
        {
            steps.Add(reader.GetString(3));
        }

        return steps;
    }

    [Fact]
    public void The_filter_round_trips_through_the_query_string()
    {
        var filter = AuditFilter.Create(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 18), "bob & co", "signin.", AuditResult.Failure,
            "Europe/London", ["user.", "signin.", "made-up."]);

        var query = filter.ToQueryString();

        Assert.Equal("?from=2026-12-01&to=2026-12-18&tz=Europe%2FLondon&area=signin.&area=user.&user=bob%20%26%20co&action=signin.&result=failure", query);
        Assert.Equal(filter, AuditFilter.FromQuery(new QueryCollection(QueryHelpers.ParseQuery(query))));
        Assert.Equal(AuditFilter.None, AuditFilter.FromQuery(new QueryCollection(QueryHelpers.ParseQuery("?from=yesterday&result=7&user=%20&area=nope."))));
    }

    [Fact]
    public async Task Days_are_counted_in_the_viewers_time_zone_and_areas_add_up()
    {
        using var factory = new HomePortFactory();
        var day = new DateOnly(2026, 12, 18);
        var midnightUtc = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await SeedAsync(factory,
            new AuditEntry { Time = midnightUtc.AddHours(-1), Action = "signin.ok" },
            new AuditEntry { Time = midnightUtc.AddHours(1), Action = "user.update" },
            new AuditEntry { Time = midnightUtc.AddHours(5), Action = "tab.update" },
            new AuditEntry { Time = midnightUtc.AddHours(7), Action = "bookmark-category.create" });

        // 18 December in Chicago is 06:00 UTC to 06:00 UTC the next day; in UTC it starts at midnight.
        var chicago = OperatingSystem.IsWindows() ? "Central Standard Time" : "America/Chicago";
        Assert.Equal(1, await CountAsync(factory, AuditFilter.Create(day, day, null, null, AuditResult.Any, chicago)));
        Assert.Equal(3, await CountAsync(factory, AuditFilter.Create(day, day, null, null, AuditResult.Any)));
        Assert.Equal(1, await CountAsync(factory, AuditFilter.Create(day, day, null, null, AuditResult.Any, "UTC-06:00")));
        Assert.Equal(2, await CountAsync(factory, AuditFilter.Create(null, null, null, null, AuditResult.Any, null, ["signin.", "user."])));
        Assert.Equal(1, await CountAsync(factory, AuditFilter.Create(null, null, null, null, AuditResult.Any, null, ["bookmark"])));
        Assert.Equal(1, await CountAsync(factory, AuditFilter.Create(null, null, null, "user", AuditResult.Any, null, ["signin.", "user."])));
    }

    [Fact]
    public void A_day_starts_at_its_first_minute_where_the_clocks_change_at_midnight()
    {
        // Clocks go forward from 00:00 to 01:00 here; 01:00 at UTC-3 is 04:00 UTC.
        var springForward = TimeZoneInfo.CreateCustomTimeZone("test-forward", TimeSpan.FromHours(-4), "test", "test", "test",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 9, 6),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 4, 5))]);

        Assert.Equal(new DateTime(2026, 9, 6, 4, 0, 0, DateTimeKind.Utc), AuditFilter.StartOfDay(new DateOnly(2026, 9, 6), springForward));
        Assert.Equal(new DateTime(2026, 9, 7, 3, 0, 0, DateTimeKind.Utc), AuditFilter.StartOfDay(new DateOnly(2026, 9, 7), springForward));
    }

    [Fact]
    public async Task Pages_hold_fifty_entries_newest_first()
    {
        using var factory = new HomePortFactory();
        await SeedAsync(factory, [.. Enumerable.Range(0, 120).Select(i => Entry(-i / 24.0, null, null, $"test.{i:D3}"))]);

        var (first, total) = await PageAsync(factory, AuditFilter.None, 1);
        var (last, _) = await PageAsync(factory, AuditFilter.None, 3);
        var (beyond, _) = await PageAsync(factory, AuditFilter.None, 4);

        Assert.Equal(120, total);
        Assert.Equal(50, first.Count);
        Assert.Equal("test.000", first[0].Action);
        Assert.Equal("test.049", first[^1].Action);
        Assert.Equal(20, last.Count);
        Assert.Equal("test.119", last[^1].Action);
        Assert.Empty(beyond);
    }

    [Fact]
    public async Task Pruning_deletes_in_batches_what_is_older_than_the_retention_period()
    {
        using var factory = new HomePortFactory();
        await SaveRetentionAsync(factory, 30);
        await SeedAsync(factory, [.. Enumerable.Range(0, AuditRetention.BatchSize * 2 + 500).Select(_ => Old(-31, "test.old")), Old(-29, "test.recent")]);

        var deleted = await factory.QueryAsync(db => AuditRetention.PruneAsync(db, new FixedClock(Later), Later, Cancel));

        Assert.Equal(AuditRetention.BatchSize * 2 + 500, deleted);
        var left = await factory.QueryAsync(db => db.AuditLog.OrderBy(a => a.Id).ToListAsync(Cancel));
        Assert.Equal(["test.recent", "audit.prune", "audit.prune", "audit.prune"], left.Select(a => a.Action));
        Assert.Equal(["1000 entry(ies) older than 30 day(s)", "1000 entry(ies) older than 30 day(s)", "500 entry(ies) older than 30 day(s)"], left.Skip(1).Select(a => a.Detail));

        // The 29-day-old entry goes once it passes 30 days.
        Assert.Equal(0, await factory.QueryAsync(db => AuditRetention.PruneAsync(db, new FixedClock(Later.AddHours(12)), Later.AddHours(12), Cancel)));
        Assert.Equal(1, await factory.QueryAsync(db => AuditRetention.PruneAsync(db, new FixedClock(Later.AddDays(2)), Later.AddDays(2), Cancel)));
    }

    [Fact]
    public async Task A_prune_stopped_after_one_batch_records_exactly_that_batch()
    {
        using var factory = new HomePortFactory();
        await SaveRetentionAsync(factory, 30);
        await SeedAsync(factory, [.. Enumerable.Range(0, AuditRetention.BatchSize * 2 + 500).Select(_ => Old(-31, "test.old"))]);
        using var stop = new CancellationTokenSource();
        var options = new DbContextOptionsBuilder<HomePortDb>()
            .UseSqlite($"Data Source={factory.DatabasePath};Pooling=False")
            .AddInterceptors(new CancelAfterCommit(stop))
            .Options;

        await using (var db = new HomePortDb(options))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AuditRetention.PruneAsync(db, new FixedClock(Later), Later, stop.Token));
        }

        var left = await factory.QueryAsync(db => db.AuditLog.ToListAsync(Cancel));
        Assert.Equal(AuditRetention.BatchSize + 500, left.Count(a => a.Action == "test.old"));
        Assert.Equal($"{AuditRetention.BatchSize} entry(ies) older than 30 day(s)", Assert.Single(left, a => a.Action == "audit.prune").Detail);
    }

    private sealed class CancelAfterCommit(CancellationTokenSource stop) : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            stop.CancelAsync();
    }

    [Fact]
    public async Task Pruning_keeps_365_days_by_default_and_everything_at_zero()
    {
        using var factory = new HomePortFactory();
        await SeedAsync(factory, Old(-366, "test.year"), Old(-364, "test.kept"));

        Assert.Equal(1, await factory.QueryAsync(db => AuditRetention.PruneAsync(db, new FixedClock(Later), Later, Cancel)));

        await SaveRetentionAsync(factory, 0);
        Assert.Equal(0, await factory.QueryAsync(db => AuditRetention.PruneAsync(db, new FixedClock(Later.AddYears(5)), Later.AddYears(5), Cancel)));
    }

    [Fact]
    public async Task Only_admins_change_the_retention_period()
    {
        using var factory = new HomePortFactory();
        var admin = new CurrentUser(1, "root", GroupLevels.Admin, "s1");
        var coAdmin = new CurrentUser(2, "deputy", GroupLevels.CoAdmin, "s2");

        var refused = await factory.QueryAsync(db => AuditRetention.SetDaysAsync(db, coAdmin, 1, TimeProvider.System, Confirmed.Done, Cancel));
        var outOfRange = await factory.QueryAsync(db => AuditRetention.SetDaysAsync(db, admin, -1, TimeProvider.System, Confirmed.Done, Cancel));
        Assert.Equal(StatusCodes.Status403Forbidden, refused?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, outOfRange?.Status);
        Assert.Equal(365, await RetentionAsync(factory));

        Assert.Null(await factory.QueryAsync(db => AuditRetention.SetDaysAsync(db, admin, 90, TimeProvider.System, Confirmed.Done, Cancel)));
        Assert.Equal(90, await RetentionAsync(factory));
        var entry = Assert.Single(await factory.AuditAsync("audit.retention"));
        Assert.Equal(("root", "365 to 90 day(s)"), (entry.Username, entry.Detail));
    }

    [Fact]
    public async Task The_page_is_for_co_admins_and_only_admins_see_the_export()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("page-admin", GroupLevels.Admin));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("page-co", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("page-user", GroupLevels.User));
        await SeedAsync(factory, Entry(0, null, null, "test.visible"));

        var adminHtml = await admin.GetStringAsync(new Uri("/admin/audit", UriKind.Relative), Cancel);
        var coAdminHtml = await coAdmin.GetStringAsync(new Uri("/admin/audit", UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri("/admin/audit", UriKind.Relative), Cancel);

        Assert.Contains("test.visible", adminHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/admin/audit/export\"", adminHtml, StringComparison.Ordinal);
        Assert.Contains("test.visible", coAdminHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Export CSV", coAdminHtml, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("/admin/audit", HomePort.Web.Components.Admin.AdminNav.Items.Select(i => i.Href));
    }

    [Theory]
    [InlineData("?from=0001-01-01", "Asia/Tokyo")]
    [InlineData("?to=9999-12-30", "America/New_York")]
    [InlineData("?from=0001-01-01&to=9999-12-31", "Pacific/Kiritimati")]
    public async Task Days_at_the_ends_of_the_calendar_export_everything_instead_of_failing(string days, string zone)
    {
        // The zone really is that zone, not the UTC fallback, so the edge is really reached.
        Assert.NotEqual(TimeSpan.Zero, HomePort.Web.Components.Admin.BrowserTimeZone.Find(zone).Zone.BaseUtcOffset);
        var query = days + "&tz=" + Uri.EscapeDataString(zone);
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("csv-edges", GroupLevels.Admin));
        await SeedAsync(factory, Entry(-1, null, null, "tab.update", "Tab 1 'x'"));

        using var response = await admin.GetAsync(new Uri("/admin/audit/export" + query, UriKind.Relative), Cancel);
        var csv = await response.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("tab.update", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void A_day_that_starts_outside_the_representable_range_is_clamped()
    {
        var tokyo = TimeZoneInfo.CreateCustomTimeZone("test-tokyo", TimeSpan.FromHours(9), "test", "test");
        var newYork = TimeZoneInfo.CreateCustomTimeZone("test-new-york", TimeSpan.FromHours(-5), "test", "test");

        Assert.Equal(DateTime.MinValue, AuditFilter.StartOfDay(DateOnly.MinValue, tokyo));
        Assert.Equal(new DateTime(9999, 12, 31, 5, 0, 0, DateTimeKind.Utc), AuditFilter.StartOfDay(new DateOnly(9999, 12, 31), newYork));
    }

    [Fact]
    public async Task Admins_export_the_filtered_log_as_safe_csv()
    {
        using var factory = new HomePortFactory();
        var adminUser = await factory.AddUserAsync("csv-admin", GroupLevels.Admin);
        using var admin = await factory.SignedInClientAsync(adminUser);
        await SeedAsync(factory,
            Entry(-1, null, "=cmd", "signin.failed", "password=Pw-0123456789abcdef0123, ip=10.0.0.9"),
            Entry(-1, null, null, "tab.update", "Tab 1 'x'"));

        using var response = await admin.GetAsync(new Uri("/admin/audit/export?action=signin.&result=failure", UriKind.Relative), Cancel);
        var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);
        var csv = Encoding.UTF8.GetString(bytes.AsSpan(3));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.StartsWith("attachment;", response.Content.Headers.ContentDisposition?.ToString(), StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(AuditCsv.Header, lines[0]);
        Assert.Equal(",,'=cmd,signin.failed,failure,\"password=***, ip=10.0.0.9\",", lines[1][lines[1].IndexOf(',', StringComparison.Ordinal)..]);
        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain("0123456789abcdef", csv, StringComparison.Ordinal);
        var export = Assert.Single(await factory.AuditAsync("audit.export"));
        Assert.Equal((adminUser.Id, "?action=signin.&result=failure"), (export.UserId, export.Detail));
    }

    [Fact]
    public async Task The_export_entry_masks_secret_looking_filter_text_but_the_export_still_uses_it()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("mask-admin", GroupLevels.Admin));
        await SeedAsync(factory, Entry(-1, null, "token=abc123secret", "test.odd-name"), Entry(-1, null, "bob", "test.other"));

        using var response = await admin.GetAsync(new Uri("/admin/audit/export?user=token%3Dabc123secret&action=apikey%3Dzz9", UriKind.Relative), Cancel);
        var csv = await response.Content.ReadAsStringAsync(Cancel);
        using var matching = await admin.GetAsync(new Uri("/admin/audit/export?user=token%3Dabc123secret", UriKind.Relative), Cancel);
        var matchingCsv = await matching.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("test.odd-name", matchingCsv, StringComparison.Ordinal);
        Assert.DoesNotContain("test.other", matchingCsv, StringComparison.Ordinal);
        var details = (await factory.AuditAsync("audit.export")).Select(e => e.Detail!).ToList();
        Assert.Equal(2, details.Count);
        Assert.All(details, detail =>
        {
            Assert.DoesNotContain("abc123secret", detail, StringComparison.Ordinal);
            Assert.DoesNotContain("zz9", detail, StringComparison.Ordinal);
            Assert.StartsWith("?user=token%3D", detail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_to_date_on_the_last_possible_day_includes_everything_after_from()
    {
        using var factory = new HomePortFactory();
        await SeedAsync(factory, Entry(-1, null, null, "test.a"), Entry(0, null, null, "test.b"));
        var filter = AuditFilter.FromQuery(new QueryCollection(QueryHelpers.ParseQuery("?from=2026-12-18&to=9999-12-31")));

        Assert.Equal(DateOnly.MaxValue, filter.To);
        Assert.Equal(1, await CountAsync(factory, filter));
        Assert.Equal(2, await CountAsync(factory, filter with { From = null }));
    }

    [Fact]
    public async Task Only_admins_can_export_and_only_from_homeport_itself()
    {
        using var factory = new HomePortFactory();
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("x-admin", GroupLevels.Admin));
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("x-co", GroupLevels.CoAdmin));
        using var anonymous = factory.AnonymousClient();
        var path = new Uri("/admin/audit/export", UriKind.Relative);

        using var coAdminResponse = await coAdmin.GetAsync(path, Cancel);
        using var anonymousResponse = await anonymous.GetAsync(path, Cancel);
        using var crossSite = new HttpRequestMessage(HttpMethod.Get, path);
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var crossSiteResponse = await admin.SendAsync(crossSite, Cancel);

        Assert.Equal(HttpStatusCode.Forbidden, coAdminResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Found, anonymousResponse.StatusCode);
        Assert.Contains("/signin", anonymousResponse.Headers.Location?.OriginalString, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResponse.StatusCode);
        Assert.Empty(await factory.AuditAsync("audit.export"));
    }

    private static AuditEntry Entry(double days, int? userId, string? username, string action, string? detail = null) =>
        new() { Time = Now.AddDays(days), UserId = userId, Username = username, Action = action, Detail = detail };

    private static AuditEntry Old(double days, string action) => new() { Time = Later.AddDays(days), Action = action };

    private static DateOnly Day(int days) => DateOnly.FromDateTime(Now.AddDays(days));

    private static Task SeedAsync(HomePortFactory factory, params AuditEntry[] entries) => factory.UpdateAsync(async db =>
    {
        db.AuditLog.AddRange(entries);
        await db.SaveChangesAsync(Cancel);
    });

    private static Task<int> CountAsync(HomePortFactory factory, AuditFilter filter) =>
        factory.QueryAsync(async db => (await filter.PageAsync(db, 1, Cancel)).Total);

    private static Task<(List<AuditEntry> Rows, int Total)> PageAsync(HomePortFactory factory, AuditFilter filter, int page) =>
        factory.QueryAsync(db => filter.PageAsync(db, page, Cancel));

    private static Task SaveRetentionAsync(HomePortFactory factory, int days) =>
        factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AuditSettings.Section, new AuditSettings { RetentionDays = days }, Cancel));

    private static Task<int> RetentionAsync(HomePortFactory factory) =>
        factory.QueryAsync(async db => (await new SettingsStore(db, TimeProvider.System).GetAsync<AuditSettings>(AuditSettings.Section, Cancel)).RetentionDays);

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
