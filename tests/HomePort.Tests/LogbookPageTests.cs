using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Logbook;

namespace HomePort.Tests;

/// <summary>The Logbook page says what the types HomePort knows mean, in a sentence (docs/logbook-events.md §8).</summary>
public sealed partial class LogbookPageTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
    private const string Since = "Tue 1 Dec 2026, 08:30 (UTC)";
    private const string Reported = "Thu 3 Dec 2026, 10:00 (UTC)";
    private const string Period = "Tue 1 Dec 2026, 08:30 and " + Reported;

    private static readonly byte[] Key = NewKey();

    private static byte[] NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportSubjectPublicKeyInfo();
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(2, 3, 7, "Rigging says it lost 12 events (2 alerts, 3 warnings and 7 info events) between " + Period + ". They aren't in this Logbook.")]
    [InlineData(1, 0, 1200, "Rigging says it lost 1,201 events (1 alert and 1,200 info events) between " + Period + ". They aren't in this Logbook.")]
    [InlineData(0, 4, 0, "Rigging says it lost 4 warnings between " + Period + ". They aren't in this Logbook.")]
    [InlineData(1, 0, 0, "Rigging says it lost 1 alert between " + Period + ". It isn't in this Logbook.")]
    [InlineData(int.MaxValue, int.MaxValue, 0, "Rigging says it lost 4,294,967,294 events (2,147,483,647 alerts and 2,147,483,647 warnings) between " + Period + ". They aren't in this Logbook.")]
    public async Task A_loss_report_says_how_many_events_and_alerts_were_lost(int alerts, int warnings, int infos, string sentence)
    {
        var id = await AddAsync(LogbookEvent.DroppedType, "warning", null,
            new { dropped = new { info = infos, warning = warnings, alert = alerts }, since = "2026-12-01T08:30:00.000Z" });

        await SaysAsync(id, sentence);
    }

    [Theory]
    [InlineData("alex", "none", "any", "Rigging says alex changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("alex", "listed", "listed", "Rigging says alex changed one of its security settings so that it protects less than before. The setting trusted proxies stayed listed: what changed is a detail that isn't sent here.")]
    [InlineData(null, "none", "any", "Rigging says one of its security settings was changed so that it protects less than before. The setting trusted proxies went from none to any. No name came with it, so it was changed in Rigging's configuration or automatically.")]
    [InlineData("al\u202Eex", "none", "any", "Rigging says someone (hidden: unusual characters) changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("<b>alex</b> & co", "none", "any", "Rigging says <b>alex</b> & co changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("password=hunter22", "none", "any", "Rigging says someone (hidden: looks like a credential) changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("password%3Dhunter22", "none", "any", "Rigging says someone (hidden: looks like a credential) changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("\u3164 \u2800", "none", "any", "Rigging says someone (hidden: unusual characters) changed one of its security settings so that it protects less than before. The setting trusted proxies went from none to any.")]
    public async Task A_weakened_setting_says_who_changed_what(string? by, string before, string after, string sentence)
    {
        var data = new Dictionary<string, string> { ["setting"] = "trusted-proxies", ["before"] = before, ["after"] = after };
        if (by is not null)
        {
            data["by"] = by;
        }

        var html = await SaysAsync(await AddAsync(LogbookEvent.WeakenedType, "alert", "trusted-proxies", data), sentence);

        Assert.DoesNotContain("<b>alex", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", html, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter22", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loss_report_from_before_it_started_counting_says_only_when_it_was_sent()
    {
        var id = await AddAsync(LogbookEvent.DroppedType, "warning", null,
            new { dropped = new { info = 0, warning = 0, alert = 2 }, since = "2026-12-04T08:30:00.000Z" });

        await SaysAsync(id, "Rigging says it lost 2 alerts up to " + Reported + ". They aren't in this Logbook.");
    }

    [Fact]
    public async Task A_settings_name_isnt_taken_for_a_token_once_its_hyphens_are_spaces()
    {
        var id = await AddAsync(LogbookEvent.WeakenedType, "alert", "bearer-authentication",
            new { setting = "bearer-authentication", by = "alex", before = "required", after = "optional" });

        await SaysAsync(id, "Rigging says alex changed one of its security settings so that it protects less than before. The setting bearer authentication went from required to optional.");
    }

    [Theory]
    [InlineData(LogbookSilence.SilentType, """{"lastHeard":"2026-12-01T08:30:00.000Z"}""", "Rigging stopped reporting on " + Since + ", when HomePort last heard from it.")]
    [InlineData(LogbookSilence.SilentType, """{"lastHeard":"never"}""", "Rigging hadn't reported since it was approved, up to " + Reported + ".")]
    [InlineData(LogbookSilence.HeardType, "{}", "Rigging started reporting again on " + Reported + ".")]
    [InlineData(LogbookRotation.RotatedType, """{"keyId":"k","generation":2}""", "Rigging replaced the key it signs its events with.")]
    [InlineData(LogbookSources.DisconnectedType, """{"note":"Rigging disconnected itself"}""", "Rigging disconnected itself on " + Reported + ", so its events and alerts stopped arriving here. If nobody did that in Rigging, check it. Pairing it again takes a new token.")]
    public async Task HomePorts_own_notes_are_sentences_too(string type, string data, string sentence) =>
        await SaysAsync(await AddAsync(type, "warning", null, JsonElement.Parse(data), own: true), sentence);

    [Fact]
    public async Task Anything_else_is_shown_as_the_data_it_is()
    {
        var odd = new { setting = "trusted-proxies", before = 7 };
        // A type HomePort doesn't know, one stored before HomePort checked it, and a source's event under HomePort's own type.
        foreach (var id in new[]
        {
            await AddAsync("io.rigging.exposure.changed.v1", "alert", "host/a", odd),
            await AddAsync(LogbookEvent.WeakenedType, "alert", "trusted-proxies", odd),
            await AddAsync(LogbookSilence.HeardType, "info", null, odd),
        })
        {
            var html = await PageAsync($"/admin/logbook/{id}");

            Assert.DoesNotContain("hp-logbook-sentence", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<details class=\"hp-logbook-raw\"", html, StringComparison.Ordinal);
            Assert.Contains("\"before\": 7", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(0, ", with nothing waiting to be sent")]
    [InlineData(1, ", with 1 event waiting to be sent")]
    [InlineData(1200, ", with 1,200 events waiting to be sent")]
    public async Task A_sources_page_says_how_many_events_its_last_heartbeat_had_waiting(int? queued, string words)
    {
        var id = await AddSourceAsync(queued, LogbookSourceState.Approved);

        var heard = LastHeard().Match(await PageAsync($"/admin/logbook/sources/{id}"));

        Assert.True(heard.Success);
        Assert.EndsWith("(UTC))" + words, Text(heard.Groups["text"].Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_list_of_sources_says_how_many_events_wait_only_when_some_do_and_the_source_hasnt_ended()
    {
        var waiting = await AddSourceAsync(1200, LogbookSourceState.Approved);
        var none = await AddSourceAsync(0, LogbookSourceState.Approved);
        var ended = await AddSourceAsync(7, LogbookSourceState.Revoked);

        var rows = Rows().Matches(await PageAsync("/admin/logbook/sources")).Select(m => m.Value).ToList();

        Assert.EndsWith("(UTC)), with 1,200 events waiting to be sent", Row(waiting), StringComparison.Ordinal);
        Assert.EndsWith("(UTC))", Row(none), StringComparison.Ordinal);
        Assert.DoesNotContain("Last heard", Row(ended), StringComparison.Ordinal);
        Assert.DoesNotContain("waiting", Row(ended), StringComparison.Ordinal);
        Assert.DoesNotContain("waiting to be sent", await PageAsync($"/admin/logbook/sources/{ended}"), StringComparison.Ordinal);

        string Row(int id) => Text(Assert.Single(rows, row => row.Contains($"/admin/logbook/sources/{id}\"", StringComparison.Ordinal)));
    }

    private async Task<int> AddSourceAsync(int? queued, LogbookSourceState state)
    {
        // A source lives as long as its token.
        var owner = await factory.AddUserAsync("logbook-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var row = new LogbookSource
        {
            Token = new ApiToken
            {
                Name = "Rigging on nas", Kind = ApiToken.KindService, AgentName = "rigging", TokenHash = ApiToken.HashOf("hp_" + Guid.NewGuid().ToString("N")),
                Scopes = "logbook:write", OwnerScope = "rigging", UserId = owner.Id, Created = Now, Expires = DateTime.UtcNow.AddDays(300),
            },
            Kind = "rigging", Source = "rigging://" + Guid.NewGuid().ToString("N"), Name = "Rigging on nas", SourceUrl = "https://rigging.example.com",
            RegisteredKey = Key, CurrentKey = Key, State = state, Registered = Now, Approved = Now, LastHeard = Now, Queued = queued,
        };
        await factory.UpdateAsync(async db =>
        {
            db.LogbookSources.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return row.Id;
    }

    // On the entry's page, with its data closed behind a toggle, and in the list.
    private async Task<string> SaysAsync(long id, string sentence)
    {
        var html = await PageAsync($"/admin/logbook/{id}");
        Assert.Equal(sentence, Text(Sentence().Match(html).Groups["text"].Value));
        Assert.Contains("<details class=\"hp-logbook-raw\"><summary>", html, StringComparison.Ordinal);
        Assert.Contains(sentence, Text(await PageAsync("/admin/logbook")), StringComparison.Ordinal);
        return html;
    }

    // What a reader sees of it, without the tags.
    private static string Text(string html) => Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(html, string.Empty)), " ").Trim();

    private async Task<string> PageAsync(string path)
    {
        var admin = await factory.AddUserAsync("logbook-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);
        return await client.GetStringAsync(new Uri(path, UriKind.Relative), Cancel);
    }

    private async Task<long> AddAsync(string type, string severity, string? subject, object data, bool own = false)
    {
        var source = "rigging://" + Guid.NewGuid().ToString("N");
        var members = new Dictionary<string, object>
        {
            ["specversion"] = "1.0", ["id"] = Guid.NewGuid().ToString("N"), ["source"] = source, ["type"] = type,
            ["time"] = Now.ToString(LogbookEvent.TimeFormat, System.Globalization.CultureInfo.InvariantCulture), ["datacontenttype"] = "application/json",
            ["severity"] = severity, ["data"] = data,
        };
        if (subject is not null)
        {
            members["subject"] = subject;
        }

        var entry = new LogbookEntry
        {
            Source = source, EventId = (string)members["id"], Type = type, Subject = subject, Time = Now, Received = Now, Severity = severity,
            Body = JsonSerializer.SerializeToUtf8Bytes(own ? new Dictionary<string, object> { ["data"] = data } : members),
            KeyId = own ? string.Empty : "k", Signature = own ? string.Empty : "s", Notify = LogbookNotify.None,
        };
        await factory.UpdateAsync(async db =>
        {
            db.LogbookEntries.Add(entry);
            await db.SaveChangesAsync(Cancel);
        });
        return entry.Id;
    }

    [GeneratedRegex("<p class=\"hp-logbook-sentence\">(?<text>.*?)</p>", RegexOptions.Singleline)]
    private static partial Regex Sentence();

    [GeneratedRegex("<dt>Last heard</dt><dd>(?<text>.*?)</dd>", RegexOptions.Singleline)]
    private static partial Regex LastHeard();

    [GeneratedRegex("<tr.*?</tr>", RegexOptions.Singleline)]
    private static partial Regex Rows();

    [GeneratedRegex("<!--.*?-->|<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex Tags();

    [GeneratedRegex("\\s+")]
    private static partial Regex Spaces();
}
