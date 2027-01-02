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

    private static readonly byte[] Key = NewKey();

    private static byte[] NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportSubjectPublicKeyInfo();
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(2, 3, 7, "Rigging lost 12 events (2 alerts, 3 warnings and 7 info events) since " + Since + ". They aren't in this Logbook.")]
    [InlineData(1, 0, 1200, "Rigging lost 1,201 events (1 alert and 1,200 info events) since " + Since + ". They aren't in this Logbook.")]
    [InlineData(0, 4, 0, "Rigging lost 4 warnings since " + Since + ". They aren't in this Logbook.")]
    [InlineData(1, 0, 0, "Rigging lost 1 alert since " + Since + ". It isn't in this Logbook.")]
    [InlineData(int.MaxValue, int.MaxValue, 0, "Rigging lost 4,294,967,294 events (2,147,483,647 alerts and 2,147,483,647 warnings) since " + Since + ". They aren't in this Logbook.")]
    public async Task A_loss_report_says_how_many_events_and_alerts_were_lost(int alerts, int warnings, int infos, string sentence)
    {
        var id = await AddAsync(LogbookEvent.DroppedType, "warning", null,
            new { dropped = new { info = infos, warning = warnings, alert = alerts }, since = "2026-12-01T08:30:00.000Z" });

        await SaysAsync(id, sentence);
    }

    [Theory]
    [InlineData("alex", "none", "any", "alex changed a security setting in Rigging, and it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("alex", "listed", "listed", "alex changed a security setting in Rigging, and it protects less than before. The setting trusted proxies is still listed: what changed is a detail that isn't sent here.")]
    [InlineData(null, "none", "any", "A security setting in Rigging protects less than before. The setting trusted proxies went from none to any. No name came with it, so it was changed in Rigging's configuration or automatically.")]
    [InlineData("al\u202Eex", "none", "any", "Someone whose name is hidden (it has unusual characters) changed a security setting in Rigging, and it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("<b>alex</b> & co", "none", "any", "<b>alex</b> & co changed a security setting in Rigging, and it protects less than before. The setting trusted proxies went from none to any.")]
    [InlineData("password=hunter22", "none", "any", "password=*** changed a security setting in Rigging, and it protects less than before. The setting trusted proxies went from none to any.")]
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

    [Theory]
    [InlineData(LogbookSilence.SilentType, """{"lastHeard":"2026-12-01T08:30:00.000Z"}""", "Rigging stopped reporting. HomePort last heard from it on " + Since + ".")]
    [InlineData(LogbookSilence.SilentType, """{"lastHeard":"never"}""", "Rigging stopped reporting. HomePort hasn't heard from it since you approved it.")]
    [InlineData(LogbookSilence.HeardType, "{}", "Rigging is reporting again.")]
    [InlineData(LogbookRotation.RotatedType, """{"keyId":"k","generation":2}""", "Rigging replaced the key it signs its events with.")]
    [InlineData(LogbookSources.DisconnectedType, """{"note":"Rigging disconnected itself"}""", "Rigging disconnected itself, so its events and alerts don't arrive here any more. If nobody did that in Rigging, check it, then pair it again with a new token.")]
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
        var row = new LogbookSource
        {
            Kind = "rigging", Source = "rigging://" + Guid.NewGuid().ToString("N"), Name = "Rigging on nas", SourceUrl = "https://rigging.example.com",
            RegisteredKey = Key, CurrentKey = Key, State = LogbookSourceState.Approved, Registered = Now, Approved = Now, LastHeard = Now, Queued = queued,
        };
        await factory.UpdateAsync(async db =>
        {
            db.LogbookSources.Add(row);
            await db.SaveChangesAsync(Cancel);
        });

        var heard = LastHeard().Match(await PageAsync($"/admin/logbook/sources/{row.Id}"));

        Assert.True(heard.Success);
        Assert.EndsWith("(UTC))" + words, Text(heard.Groups["text"].Value), StringComparison.Ordinal);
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

    [GeneratedRegex("<!--.*?-->|<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex Tags();

    [GeneratedRegex("\\s+")]
    private static partial Regex Spaces();
}
