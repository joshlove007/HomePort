using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin;
using HomePort.Web.Logbook;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests.Logbook;

internal static class LogbookVectorFile
{
    public static string Folder
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "HomePort.slnx")))
            {
                directory = directory.Parent;
            }

            return System.IO.Path.Combine(directory!.FullName, "docs", "vectors");
        }
    }

    public static string Path => System.IO.Path.Combine(Folder, "events-v1.json");

    private static readonly Lazy<JsonObject> Loaded = new(() => JsonNode.Parse(File.ReadAllText(Path))!.AsObject());

    public static JsonObject Read => Loaded.Value;

    public static string Text(this JsonNode? node) => node!.GetValue<string>();

    public static DateTime Time(this JsonNode? node) =>
        DateTime.ParseExact(node.Text(), LogbookEvent.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static JsonObject Named(string list, string name) => Read[list]!.AsArray().Single(x => x!["name"].Text() == name)!.AsObject();

    public static byte[] Key(string name) => Convert.FromBase64String(Named("keys", name)["spki"].Text());
}

/// <summary>Every case of the shared vectors (docs/logbook-events.md §11) through HomePort's intake.</summary>
public sealed class LogbookVectorTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static TheoryData<string> Cases() => [.. LogbookVectorFile.Read["cases"]!.AsArray().Select(c => c!["name"].Text())];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Intake_answers_as_the_vector_says(string name)
    {
        var testCase = LogbookVectorFile.Named("cases", name);
        var given = testCase["given"]!.AsObject();
        var requests = testCase["requests"]!.AsArray().Select(r => r!.AsObject()).ToList();
        using var data = new TempDirectory();
        var clock = new VectorClock { Now = requests[0]["received"].Time() };
        HomePortFactory Host() => new()
        {
            DataFolder = data.Path,
            TestServices = services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(new LogbookCaps(given["recordCap"]?.GetValue<int>() ?? 100_000, given["criticalReserve"]?.GetValue<int>() ?? 1_000));
                // No refill while a case runs.
                services.AddSingleton(_ => new LogbookLimits(TimeSpan.FromDays(1)));
                foreach (var client in new[] { SecurityAlertNetwork.Client, SecurityAlertNetwork.LanClient })
                {
                    services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => new Sink());
                }
            },
        };
        var factory = Host();
        try
        {
            var tokens = await GivenAsync(factory, given, clock.Now);
            foreach (var request in requests)
            {
                if (request["restartBefore"]!.GetValue<bool>())
                {
                    await factory.DisposeAsync();
                    factory = Host();
                }

                clock.Now = request["received"].Time();
                for (var i = 0; i < (request["repeat"]?.GetValue<int>() ?? 1); i++)
                {
                    await SendAsync(factory, request, tokens);
                }
            }
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    [Fact]
    public void The_keys_words_links_and_text_rules_agree()
    {
        var file = LogbookVectorFile.Read;
        var words = File.ReadAllBytes(Path.Combine(LogbookVectorFile.Folder, "pairing-words.txt"));
        Assert.Equal(file["words"]!["sha256"].Text(), Convert.ToHexStringLower(SHA256.HashData(words)));
        Assert.All(file["keys"]!.AsArray(), key =>
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(key!["pkcs8"].Text()), out _);
            Assert.Equal(key["spki"].Text(), Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
            Assert.Equal(key["keyId"].Text(), LogbookKeys.KeyId(ecdsa.ExportSubjectPublicKeyInfo()));
        });
        Assert.All(file["registrations"]!.AsArray(), r => Assert.Equal(r!["words"].Text(), LogbookKeys.PairingWords(
            file["homeportId"].Text(), r["source"].Text(), r["sourceUrl"].Text(), LogbookVectorFile.Key((r["drainingKey"] ?? r["currentKey"]).Text()))));
        Assert.All(file["links"]!.AsArray(), link => Assert.Equal(link!["href"]?.GetValue<string>(), LogbookPage.Link(
            JsonSerializer.SerializeToUtf8Bytes(new { data = new { link = link["link"].Text() } }), link["sourceUrl"].Text())));
        Assert.All(file["untrusted"]!.AsArray(), untrusted =>
        {
            var text = untrusted!["text"].Text();
            Assert.Equal(untrusted["ok"]!.GetValue<bool>(), text.EnumerateRunes().Count() is >= 1 and <= 128 && LogbookText.IsPlain(text));
        });
    }

    private static async Task<Dictionary<string, string>> GivenAsync(HomePortFactory factory, JsonObject given, DateTime now)
    {
        var admin = await factory.AddUserAsync("vector-admin", GroupLevels.Admin);
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        await settings.SaveAsync(LogbookSettings.Section, new LogbookSettings { HomeportId = LogbookVectorFile.Read["homeportId"].Text() }, Cancel);
        var off = given["alertsOff"]!.AsArray().Select(k => k.Text()).ToHashSet();
        var alerts = new SecurityAlertSettings { AlertsFromRigging = !off.Contains("rigging"), AlertsFromShip = !off.Contains("ship") };
        alerts.Ntfy.Enabled = true;
        await settings.SaveAsync(SecurityAlertSettings.Section, alerts, Cancel);
        await services.GetRequiredService<SecretStore>().SetAsync(SecurityAlertSettings.NtfyTopicName, "vector-topic", Cancel);

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var token in LogbookVectorFile.Read["tokens"]!.AsArray())
        {
            var secret = "hp_" + System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var row = new ApiToken
            {
                Name = token!["name"].Text(), Kind = ApiToken.KindService, AgentName = token["name"].Text(), TokenHash = ApiToken.HashOf(secret),
                Scopes = string.Join(' ', token["scopes"]!.AsArray().Select(s => s.Text())), OwnerScope = token["owner"].Text(), UserId = admin.Id,
                Created = now.AddDays(-1), Expires = now.AddDays(300), Revoked = token["valid"]!.GetValue<bool>() ? null : now.AddMinutes(-1),
            };
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
            tokens[row.Name] = secret;
            ids[row.Name] = row.Id;
        }

        foreach (var registered in given["registrations"]!.AsArray().Select(r => LogbookVectorFile.Named("registrations", r.Text())))
        {
            var current = LogbookVectorFile.Key(registered["currentKey"].Text());
            var draining = registered["drainingKey"] is { } old ? LogbookVectorFile.Key(old.Text()) : null;
            var source = new LogbookSource
            {
                Source = registered["source"].Text(), Kind = registered["source"].Text().Split("://")[0], Name = "Rigging on nas",
                SourceUrl = registered["sourceUrl"].Text(), TokenId = ids[registered["token"].Text()],
                State = Enum.Parse<LogbookSourceState>(registered["state"].Text(), ignoreCase: true),
                RegisteredKey = draining ?? current, CurrentKey = current, Generation = registered["generation"]!.GetValue<int>(),
                PreviousKey = draining,
                PreviousKeyRetires = registered["drainingCutoff"] is { } cutoff ? cutoff.Time() + LogbookRotation.Drain - LogbookIntake.FutureSkew : null,
                Registered = now.AddMinutes(-2), Approved = now.AddMinutes(-1),
            };
            db.LogbookSources.Add(source);
            await db.SaveChangesAsync(Cancel);
            db.LogbookKeys.Add(new LogbookKey { KeyId = LogbookKeys.KeyId(current), SourceId = source.Id });
            if (draining is not null)
            {
                db.LogbookKeys.Add(new LogbookKey { KeyId = LogbookKeys.KeyId(draining), SourceId = source.Id });
            }
        }

        foreach (var record in given["records"]!.AsArray())
        {
            db.LogbookEntries.Add(new LogbookEntry
            {
                Source = record!["source"].Text(), EventId = record["id"].Text(), Type = "io.rigging.test.record.v1", Time = record["time"].Time(),
                Received = record["time"].Time(), Severity = "info", Body = "{\"data\":{}}"u8.ToArray(), KeyId = "record", Signature = "record",
            });
        }

        foreach (var beat in given["heartbeatIds"]!.AsArray())
        {
            db.LogbookHeartbeats.Add(new LogbookHeartbeat
            {
                Source = beat!["source"].Text(), EventId = beat["id"].Text(), Until = beat["time"].Time() + LogbookIntake.FutureSkew,
            });
        }

        await db.SaveChangesAsync(Cancel);
        return tokens;
    }

    private static async Task SendAsync(HomePortFactory factory, JsonObject request, Dictionary<string, string> tokens)
    {
        var body = Convert.FromBase64String(request["body"].Text());
        var method = new HttpMethod(request["method"].Text());
        using var client = factory.CreateClient();
        using var message = new HttpRequestMessage(method, request["path"].Text());
        if (body.Length > 0 || method == HttpMethod.Post)
        {
            message.Content = new ByteArrayContent(body);
        }

        foreach (var header in request["headers"]!.AsArray())
        {
            var (name, value) = (header![0].Text(), header[1].Text());
            if (!message.Headers.TryAddWithoutValidation(name, value))
            {
                Assert.True(message.Content!.Headers.TryAddWithoutValidation(name, value));
            }
        }

        if (request["token"] is { } token)
        {
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + tokens[token.Text()]);
        }

        var before = await EntriesAsync(factory);
        using var response = await client.SendAsync(message, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var expect = request["expect"]!.AsObject();

        Assert.True((HttpStatusCode)expect["status"]!.GetValue<int>() == response.StatusCode,
            $"Expected {expect["status"]}, got {(int)response.StatusCode} {text}\n" +
            string.Join('\n', factory.Logs.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message)));
        if (expect["code"] is { } code)
        {
            Assert.Equal(code.Text(), JsonNode.Parse(text)!["code"].Text());
        }

        if (expect["json"] is { } json)
        {
            Assert.True(JsonNode.DeepEquals(json, JsonNode.Parse(text)), $"Expected {json.ToJsonString()}, got {text}");
        }

        if (request["parserCase"]!.GetValue<bool>())
        {
            var owner = LogbookVectorFile.Named("tokens", request["token"].Text())["owner"].Text();
            Assert.Equal(response.IsSuccessStatusCode, LogbookEvents.Parse(body, owner) is not null);
        }

        await factory.Services.GetRequiredService<LogbookNotifier>().ScanAsync(Cancel);
        var after = await EntriesAsync(factory);
        // Nothing sent changes what's stored (a duplicate with another body least of all).
        Assert.All(before, b => Assert.Equal(Stored(b), Stored(after.Single(a => a.Id == b.Id))));
        var added = after.Where(e => before.All(b => b.Id != e.Id)).ToList();
        var parsed = expect["parsed"];
        if (parsed is null || parsed["type"].Text() == LogbookEvent.HeartbeatType)
        {
            Assert.Empty(added);
        }
        else
        {
            var entry = Assert.Single(added);
            Assert.Equal(body, entry.Body);
            Assert.True(JsonNode.DeepEquals(parsed, JsonNode.Parse(entry.Body)));
            Assert.Equal(
                (parsed["id"].Text(), parsed["type"].Text(), parsed["severity"].Text(), parsed["subject"]?.GetValue<string>(), parsed["critical"]?.GetValue<string>(),
                    parsed["delivered"] is not null, parsed["time"].Time()),
                (entry.EventId, entry.Type, entry.Severity, entry.Subject, entry.Critical, entry.DeliveredBySource, DateTime.SpecifyKind(entry.Time, DateTimeKind.Utc)));
            Assert.Equal(expect["notified"]!.GetValue<bool>(), entry.Notify is LogbookNotify.Queued or LogbookNotify.Sent);
            var sourceUrl = await factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == entry.Source).Select(s => s.SourceUrl).FirstAsync(Cancel));
            Assert.Equal(expect["link"]?.GetValue<string>(), LogbookPage.Link(entry.Body, sourceUrl));
        }

        if (parsed is not null)
        {
            Assert.Equal(expect["known"]!.GetValue<bool>(), LogbookEvents.IsKnown(parsed["type"].Text()));
        }
    }

    private static (string, string, string, bool, string, string?, DateTime, DateTime) Stored(LogbookEntry e) =>
        (Convert.ToBase64String(e.Body), e.KeyId, e.Signature, e.DeliveredBySource, e.Severity, e.Critical, e.Time, e.Received);

    // The sources' events; HomePort's own notes have no key.
    private static Task<List<LogbookEntry>> EntriesAsync(HomePortFactory factory) =>
        factory.QueryAsync(db => db.LogbookEntries.AsNoTracking().Where(e => e.KeyId != string.Empty).ToListAsync(Cancel));

    private sealed class VectorClock : TimeProvider
    {
        public DateTime Now { get; set; }

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    // Security alerts go nowhere.
    private sealed class Sink : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
