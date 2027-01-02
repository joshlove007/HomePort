using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.Backups;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Certificates;
using HomePort.Web.Https;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Certificates;

/// <summary>Contract C26 (docs/admin-api.md, "Certificates"), with a made-up Rigging and an authority that exists only in the test.</summary>
public sealed class CertificatesApiTests : IDisposable
{
    private static readonly string[] Names = ["*.example.com", "example.com"];

    private static readonly string[] EmptyFields = ["names", "issuer", "notBefore", "notAfter", "fingerprint", "previous", "lastRefusal"];

    private readonly MadeCertificates _made = new();
    private readonly TempDirectory _data = new();
    private readonly ManualTimers _clock = new() { StoppedAt = DateTimeOffset.UtcNow };
    private readonly HomePortFactory _factory;
    private readonly HttpClient _client;
    private readonly StringBuilder _answers = new();
    private string? _token;

    public CertificatesApiTests()
    {
        _factory = new HomePortFactory
        {
            DataFolder = _data.Path,
            Settings = [("HomePort:PublicUrl", "https://homepage.example.com"), ("HomePort:CookieDomain", ".example.com"), ("HomePort:AdditionalHosts:0", "localhost")],
            TestServices = services => services.AddSingleton<TimeProvider>(_clock).AddSingleton(new CertificateRoots([_made.Root])),
        };
        _client = _factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string TlsFolder => Path.Combine(_data.Path, CertificateFiles.FolderName);

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _data.Dispose();
        _made.Dispose();
    }

    private sealed record Answer(HttpStatusCode Status, JsonElement Body, string? ETag, bool Replayed)
    {
        public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("code", out var code) ? code.GetString() : null;

        public string Text(string name) => Body.GetProperty(name).GetString()!;
    }

    [Fact]
    public async Task Rigging_gets_a_certificate_renews_it_and_destroys_a_compromised_key()
    {
        var asked = await AskAsync();
        Assert.Equal(HttpStatusCode.Created, asked.Status);
        Assert.Equal(Names, asked.Body.GetProperty("names").EnumerateArray().Select(name => name.GetString()));
        Assert.Equal(_clock.GetUtcNow().AddDays(7), asked.Body.GetProperty("expires").GetDateTimeOffset());

        // The answer got lost: asking again gives the same request.
        var again = await AskAsync();
        Assert.Equal((HttpStatusCode.OK, asked.Text("requestId"), asked.Text("csr")), (again.Status, again.Text("requestId"), again.Text("csr")));

        var waiting = await GetAsync();
        Assert.Equal(("pending", asked.Text("requestId")), (waiting.Text("state"), waiting.Body.GetProperty("pending").GetProperty("requestId").GetString()));
        Assert.All(EmptyFields, name => Assert.Equal(JsonValueKind.Null, waiting.Body.GetProperty(name).ValueKind));

        var first = _made.Answer(asked.Text("csr"));
        var applied = await SendAsync(asked, first);
        Assert.Equal((HttpStatusCode.OK, true, false), (applied.Status, applied.Body.GetProperty("applied").GetBoolean(), applied.Body.GetProperty("routine").GetBoolean()));
        var now = await GetAsync();
        Assert.Equal((applied.ETag, "ok", "rigging", false), (now.ETag, now.Text("state"), now.Text("owner"), now.Body.GetProperty("inUse").GetBoolean()));
        Assert.Equal(applied.Body.GetProperty("certificate").GetRawText(), now.Body.GetRawText());
        Assert.Equal(Fingerprint(first), now.Text("fingerprint"));
        Assert.Equal(["homepage.example.com"], now.Body.GetProperty("usedFor").EnumerateArray().Select(name => name.GetString()));

        // That answer got lost too, and comes again.
        var retried = await SendAsync(asked, first);
        Assert.Equal((HttpStatusCode.OK, applied.ETag), (retried.Status, retried.ETag));
        Assert.Single(await _factory.AuditAsync("certificate.install"));

        // The key leaked: a new one, then the old one goes, with the ETag of the PUT.
        var renewal = await AskAsync(newKey: true);
        Assert.Equal(HttpStatusCode.Created, renewal.Status);
        var renewed = await SendAsync(renewal, _made.Answer(renewal.Text("csr")));
        Assert.True(renewed.Body.GetProperty("routine").GetBoolean());
        Assert.Equal(Fingerprint(first), renewed.Body.GetProperty("certificate").GetProperty("previous").GetProperty("fingerprint").GetString());
        Assert.Equal(4, KeyFiles().Count);

        Assert.Equal((HttpStatusCode.PreconditionRequired, "precondition-required"), Of(await DeleteAsync("wildcard/previous", null)));
        Assert.Equal((HttpStatusCode.PreconditionRequired, "precondition-required"), Of(await DeleteAsync("wildcard/previous", "*")));
        var stale = await DeleteAsync("wildcard/previous", applied.ETag);
        Assert.Equal((HttpStatusCode.PreconditionFailed, "precondition-failed", renewed.ETag), (stale.Status, stale.Code, stale.ETag));
        Assert.Equal(4, KeyFiles().Count);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("wildcard/previous", renewed.ETag)).Status);
        Assert.Equal(2, KeyFiles().Count);

        var left = await GetAsync();
        Assert.Equal(JsonValueKind.Null, left.Body.GetProperty("previous").ValueKind);
        Assert.Equal((HttpStatusCode.NotFound, "certificates.no-previous"), Of(await DeleteAsync("wildcard/previous", left.ETag)));
        Assert.Equal((HttpStatusCode.NotFound, "certificates.request-not-found"), Of(await SendAsync(asked, first)));
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("wildcard", left.ETag)).Status);
        Assert.Empty(KeyFiles());
        Assert.Equal((HttpStatusCode.NotFound, "certificates.not-found"), Of(await GetAsync()));
        Assert.Equal(0, (await CallAsync(HttpMethod.Get, "certificates")).Body.GetProperty("certificates").GetArrayLength());
    }

    [Fact]
    public async Task A_chain_that_fails_a_check_changes_nothing_and_says_which()
    {
        var asked = await AskAsync();
        var good = _made.Answer(asked.Text("csr"));
        var (leaf, middle) = (Pem(good)[0], Pem(good)[1]);
        using var other = _made.Leaf(Names);
        using var stranger = MadeCertificates.Authority("CN=Example Stranger");
        var before = await GetAsync();
        foreach (var (chain, code) in new[]
        {
            (string.Empty, "certificates.invalid-chain"),
            ("hello", "certificates.invalid-chain"),
            (leaf + middle.Replace("-----END", "!-----END", StringComparison.Ordinal), "certificates.invalid-chain"),
            (middle + leaf, "certificates.invalid-chain"),
            (leaf + middle + middle, "certificates.invalid-chain"),
            (leaf + leaf + middle, "certificates.invalid-chain"),
            (leaf + middle + stranger.ExportCertificatePem(), "certificates.invalid-chain"),
            (leaf + middle + MadeCertificates.KeyPem(other), "certificates.invalid-chain"),
            (other.ExportCertificatePem() + "\n" + middle, "certificates.key-mismatch"),
            (_made.Answer(asked.Text("csr"), ["example.com"]), "certificates.names-mismatch"),
            (_made.Answer(asked.Text("csr"), [.. Names, "www.example.com"]), "certificates.names-mismatch"),
            (_made.Answer(asked.Text("csr"), Names, more: san => san.AddIpAddress(IPAddress.Parse("192.0.2.7"))), "certificates.names-mismatch"),
            (_made.Answer(asked.Text("csr"), [], more: san => san.AddIpAddress(IPAddress.Parse("192.0.2.7"))), "certificates.names-mismatch"),
            (_made.Answer(asked.Text("csr"), Names, more: san => san.AddEmailAddress("someone@example.com")), "certificates.names-mismatch"),
            (_made.Answer(asked.Text("csr"), [.. Names, "a.*.example.com"]), "certificates.names-mismatch"),
            (good + _made.Root.ExportCertificatePem() + "\n" + _made.Root.ExportCertificatePem(), "certificates.invalid-chain"),
            (_made.Answer(asked.Text("csr"), startsIn: -9, days: -1), "certificates.not-valid-now"),
            (_made.Answer(asked.Text("csr"), startsIn: 2), "certificates.not-valid-now"),
            (leaf, "certificates.not-trusted"),
        })
        {
            var refused = await SendAsync(asked, chain);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, code), Of(refused));
            var after = await GetAsync();
            Assert.Equal(("refused", code, before.ETag), (after.Text("state"), after.Body.GetProperty("lastRefusal").GetProperty("code").GetString(), after.ETag));
        }

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "request.too-large"), Of(await SendAsync(asked, new string('x', 64 * 1024 + 1))));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "request.too-large"), Of(await SendAsync(asked, new string('x', 200_000))));

        // The request is still open, and a root at the end is fine.
        var applied = await SendAsync(asked, good + _made.Root.ExportCertificatePem());
        Assert.Equal(HttpStatusCode.OK, applied.Status);
        Assert.Equal(JsonValueKind.Null, applied.Body.GetProperty("certificate").GetProperty("lastRefusal").ValueKind);
        Assert.Equal("ok", applied.Body.GetProperty("certificate").GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_last_valid_certificate_for_homeports_own_name_stays_while_https_is_on()
    {
        var last = (HttpStatusCode.Conflict, (string?)"certificates.last-one");
        await MakeAsync("wildcard");
        var etag = await MakeAsync("wildcard");
        await HttpsAsync(HttpsState.On);
        Assert.Equal((HttpStatusCode.PreconditionFailed, "precondition-failed"), Of(await DeleteAsync("wildcard", "\"old\"")));
        var kept = await DeleteAsync("wildcard", etag);
        Assert.Equal(last, Of(kept));
        Assert.Contains("homepage.example.com", kept.Text("detail"), StringComparison.Ordinal);
        Assert.Equal("homepage.example.com", kept.Text("name"));
        Assert.Equal(etag, (await GetAsync()).ETag);

        // A leaked key can always go once there's a new certificate, and one of two certificates can too.
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("wildcard/previous", etag)).Status);
        var other = await MakeAsync("other");
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("wildcard", (await GetAsync()).ETag)).Status);
        Assert.Equal(last, Of(await DeleteAsync("other", other)));

        // A request that has no certificate yet isn't one, so it doesn't stand in for the last, and can go itself.
        await AskAsync("waiting");
        Assert.Equal(last, Of(await DeleteAsync("other", other)));
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("waiting", (await GetAsync("waiting")).ETag)).Status);

        // The previous one is the last when the current one's key is gone. Once both are gone, there's nothing left to keep.
        other = await MakeAsync("other");
        var stored = (await SettingsAsync()).Find("other")!;
        void Lose(string file) => KeyFiles().Where(path => Path.GetFileName(path).StartsWith(file, StringComparison.Ordinal)).ToList().ForEach(File.Delete);
        Lose(stored.Current!.File);
        Assert.Equal(last, Of(await DeleteAsync("other/previous", other)));
        Assert.Equal(last, Of(await DeleteAsync("other", other)));
        Lose(stored.Previous!.File);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("other", other)).Status);

        // One for other names doesn't stand in for it, and can't push it out by being renewed over it either.
        etag = await MakeAsync("wildcard");
        await MakeAsync("app", "app.example.com");
        Assert.Equal(last, Of(await DeleteAsync("wildcard", etag)));
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("app", (await GetAsync("app")).ETag)).Status);
        await MakeAsync("wildcard", "app.example.com");
        var pushing = await AskAsync("wildcard", names: ["app.example.com"]);
        var chain = _made.Answer(pushing.Text("csr"));
        var refused = await SendAsync(pushing, chain);
        Assert.Equal((last, "homepage.example.com"), (Of(refused), refused.Text("name")));
        Assert.Contains("under another id first, then send this one again", refused.Text("detail"), StringComparison.Ordinal);
        Assert.Equal(last, Of(await DeleteAsync("wildcard/previous", (await GetAsync()).ETag)));

        // What it says to do works, with the same request and chain.
        await MakeAsync("spare");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(pushing, chain)).Status);

        // Once it has expired it's kept as long as nothing else has the name, and a valid one takes over.
        _clock.Advance(TimeSpan.FromDays(100));
        _token = null;
        Assert.Equal(last, Of(await DeleteAsync("spare", (await GetAsync("spare")).ETag)));
        await MakeAsync("other");
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("spare", (await GetAsync("spare")).ETag)).Status);

        // While going back is still being tried, https may be on again in a moment.
        etag = (await GetAsync("other")).ETag;
        await HttpsAsync(HttpsState.Testing);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section,
            new AddressSettings { Pending = new PendingAddress { Id = "1", Until = _clock.GetUtcNow().UtcDateTime.AddMinutes(2), Sections = [new SectionBefore { Section = HttpsSettings.Section, Json = "{\"state\":\"On\"}" }] } }, Ct));
        Assert.Equal(last, Of(await DeleteAsync("other", etag)));
        await _factory.UpdateAsync(db => db.Settings.Where(s => s.Name == AddressSettings.Section).ExecuteDeleteAsync(Ct));
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync("other", etag)).Status);
    }

    [Fact]
    public async Task While_homeport_moves_to_another_name_the_last_certificate_of_either_stays_and_the_answer_says_whose()
    {
        const string Old = "homepage.example.com", New = "portal.example.com";
        async Task RefusedAsync(Task<Answer> sent, string name, bool both)
        {
            var answer = await sent;
            Assert.Equal((HttpStatusCode.Conflict, "certificates.last-one"), Of(answer));
            Assert.Equal(name, answer.Text("name"));
            Assert.Equal((both || name == Old, both || name == New),
                (answer.Text("detail").Contains(Old, StringComparison.Ordinal), answer.Text("detail").Contains(New, StringComparison.Ordinal)));
        }

        async Task<Answer> DropAsync(string id) => await DeleteAsync(id, (await GetAsync(id)).ETag);
        await MakeAsync("wildcard");
        await HttpsAsync(HttpsState.On);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AddressSettings.Section, new AddressSettings
        {
            Saved = new AddressValues { PublicUrl = $"https://{New}:8443" },
            Pending = new PendingAddress { Id = "1", Until = _clock.GetUtcNow().UtcDateTime.AddMinutes(2), OldPublicUrl = $"https://{Old}:8443" },
        }, Ct));

        // One certificate for both: the old name first, and with that one covered, the new one.
        await RefusedAsync(DropAsync("wildcard"), Old, both: true);
        await MakeAsync("old", Old);
        await RefusedAsync(DropAsync("wildcard"), New, both: false);
        await MakeAsync("new", New);
        Assert.Equal(HttpStatusCode.NoContent, (await DropAsync("wildcard")).Status);
        await RefusedAsync(DropAsync("old"), Old, both: false);
        await RefusedAsync(DropAsync("new"), New, both: false);

        // The same for a chain that would push it out.
        await MakeAsync("wildcard");
        Assert.Equal(HttpStatusCode.NoContent, (await DropAsync("old")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await DropAsync("new")).Status);
        await MakeAsync("wildcard", "app.example.com");
        var pushing = await AskAsync("wildcard", names: ["app.example.com"]);
        var chain = _made.Answer(pushing.Text("csr"));
        await RefusedAsync(SendAsync(pushing, chain), Old, both: true);
        await MakeAsync("old", Old);
        await RefusedAsync(SendAsync(pushing, chain), New, both: false);
        await MakeAsync("new", New);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(pushing, chain)).Status);
    }

    [Fact]
    public async Task The_same_certificate_takes_the_last_good_chain_and_a_closed_request_nothing_else()
    {
        var asked = await AskAsync();
        var shortWay = _made.Answer(asked.Text("csr"));
        var leaf = Pem(shortWay)[0];
        var longWay = leaf + _made.LongWay();
        var etag = (await SendAsync(asked, shortWay)).ETag;

        var longer = await SendAsync(asked, longWay);
        Assert.Equal(HttpStatusCode.OK, longer.Status);
        Assert.NotEqual(etag, longer.ETag);
        Assert.Equal(3, await StoredChainAsync());
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.not-trusted"), Of(await SendAsync(asked, leaf)));
        Assert.Equal(3, await StoredChainAsync());
        var shorter = await SendAsync(asked, shortWay);
        Assert.Equal((HttpStatusCode.OK, etag), (shorter.Status, shorter.ETag));
        Assert.Equal(2, await StoredChainAsync());
        Assert.Equal((HttpStatusCode.Conflict, "certificates.request-used"), Of(await SendAsync(asked, _made.Answer(asked.Text("csr")))));

        // A root at the end makes no difference, whichever way was sent last: it's still what's stored.
        var root = _made.Root.ExportCertificatePem() + "\n";
        foreach (var (chain, tag) in new[]
        {
            (shortWay + root, etag), (shortWay, etag), (shortWay + root, etag), (longWay + root, longer.ETag), (longWay, longer.ETag), (longWay + root, longer.ETag),
            (shortWay + root, etag), (shortWay, etag),
        })
        {
            var again = await SendAsync(asked, chain);
            Assert.Equal((HttpStatusCode.OK, tag, tag), (again.Status, again.ETag, (await GetAsync()).ETag));
            Assert.Equal(tag == etag ? 2 : 3, await StoredChainAsync());
        }

        Assert.Equal(4, (await _factory.AuditAsync("certificate.chain")).Count);

        // As the previous one: only exactly what's stored.
        var renewal = await AskAsync();
        Assert.Equal(HttpStatusCode.Created, renewal.Status);
        var renewed = _made.Answer(renewal.Text("csr"));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewal, renewed)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(asked, shortWay)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(asked, shortWay + root)).Status);
        Assert.Equal((HttpStatusCode.Conflict, "certificates.request-used"), Of(await SendAsync(asked, longWay)));

        // A late retry of what's stored is fine, even once it has expired. Another chain isn't.
        _clock.Advance(TimeSpan.FromDays(100));
        _token = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewal, renewed)).Status);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.not-valid-now"), Of(await SendAsync(renewal, Pem(renewed)[0] + _made.LongWay())));
        Assert.Equal("expired", (await GetAsync()).Text("state"));
    }

    [Fact]
    public async Task Asking_checks_the_id_and_names_and_limits_what_waits()
    {
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.invalid-id"), Of(await AskAsync("../keys")));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.invalid-id"), Of(await AskAsync("-a")));
        foreach (var bad in new[] { [], ["https://example.com"], ["a.*.example.com"], ["10.0.0.1"], Enumerable.Range(0, 101).Select(i => $"a{i}.example.com").ToArray() })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.invalid-names"), Of(await AskAsync("one", names: bad)));
        }

        foreach (var foreign in new[] { "example.net", "badexample.com", "*.example.net" })
        {
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "certificates.name-not-allowed"), Of(await AskAsync("one", names: ["example.com", foreign])));
        }

        var first = await AskAsync("one");
        Assert.Equal((HttpStatusCode.Conflict, "certificates.request-pending"), Of(await AskAsync("one", names: ["app.example.com"])));
        var replaced = await AskAsync("one", newKey: true, names: ["app.example.com"]);
        Assert.Equal(HttpStatusCode.Created, replaced.Status);
        Assert.Single(KeyFiles());
        Assert.Equal((HttpStatusCode.NotFound, "certificates.request-not-found"), Of(await SendAsync(first, _made.Answer(first.Text("csr")))));

        for (var i = 1; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await AskAsync($"more-{i}")).Status);
        }

        Assert.Equal((HttpStatusCode.Conflict, "certificates.too-many-requests"), Of(await AskAsync("eleven")));
        Assert.Equal(HttpStatusCode.Created, (await AskAsync("one", newKey: true)).Status);

        // One whose key is gone doesn't count. Neither does one that ran out.
        File.Delete(KeyFiles()[0]);
        Assert.Equal(HttpStatusCode.Created, (await AskAsync("eleven")).Status);
        _clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal((HttpStatusCode.NotFound, "certificates.request-not-found"), Of(await SendAsync(replaced, "x")));
        Assert.Equal(HttpStatusCode.Created, (await AskAsync("twelve")).Status);
    }

    [Fact]
    public async Task After_a_restore_on_a_new_server_a_request_without_its_key_is_not_waiting()
    {
        var renewed = await AskAsync("renewed");
        var chain = _made.Answer(renewed.Text("csr"));
        await SendAsync(renewed, chain);
        var renewal = await AskAsync("renewed");
        var fresh = await AskAsync("fresh");

        // Keys aren't in backups, so this is all a new server has.
        Directory.Delete(TlsFolder, recursive: true);
        foreach (var (id, request) in new[] { ("renewed", renewal), ("fresh", fresh) })
        {
            var known = await GetAsync(id);
            Assert.Equal(("needs-certificate", JsonValueKind.Null), (known.Text("state"), known.Body.GetProperty("pending").ValueKind));
            Assert.Equal((HttpStatusCode.NotFound, "certificates.request-not-found"), Of(await SendAsync(request, _made.Answer(request.Text("csr")))));
            var again = await AskAsync(id);
            Assert.Equal(HttpStatusCode.Created, again.Status);
            Assert.NotEqual(request.Text("csr"), again.Text("csr"));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(again, _made.Answer(again.Text("csr")))).Status);
            Assert.Equal("ok", (await GetAsync(id)).Text("state"));
        }

        Assert.Equal((HttpStatusCode.NotFound, "certificates.request-not-found"), Of(await SendAsync(renewed, chain)));
    }

    [Fact]
    public async Task A_refusal_goes_with_its_request()
    {
        var asked = await AskAsync();
        await SendAsync(asked, _made.Answer(asked.Text("csr")));
        var renewal = await AskAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(renewal, "x")).Status);
        Assert.Equal(JsonValueKind.Object, (await GetAsync()).Body.GetProperty("lastRefusal").ValueKind);

        // The moment it runs out, and after the clean-up.
        _clock.Advance(TimeSpan.FromDays(7));
        _token = null;
        for (var i = 0; i < 2; i++)
        {
            var now = await GetAsync();
            Assert.Equal(("ok", JsonValueKind.Null, JsonValueKind.Null),
                (now.Text("state"), now.Body.GetProperty("pending").ValueKind, now.Body.GetProperty("lastRefusal").ValueKind));
            await _factory.Services.GetRequiredService<CertificateHousekeeping>().RunAsync(Ct);
        }

        await _factory.UpdateAsync(async db =>
            Assert.DoesNotContain("invalid-chain", (await db.Settings.SingleAsync(s => s.Name == CertificateSettings.Section, Ct)).Json, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Everyone_who_asks_at_once_hears_that_certificates_can_be_kept()
    {
        var files = _factory.Services.GetRequiredService<CertificateFiles>();
        using var stop = new CancellationTokenSource();
        var cleaning = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                files.DeleteHalfWritten();
            }
        }, Ct);
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(files.CanWrite, Ct)));
        await stop.CancelAsync();
        await cleaning;
        Assert.All(answers, Assert.True);
        Assert.Empty(Directory.EnumerateFiles(TlsFolder, "probe-*"));
    }

    [Fact]
    public async Task Calls_at_the_same_moment_and_answers_that_got_lost_leave_one_key()
    {
        // Two at once for the same id: one makes it, the other gets the same.
        var both = await Task.WhenAll(AskAsync(), AskAsync());
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Created], both.Select(a => a.Status).Order());
        Assert.Equal(both[0].Text("csr"), both[1].Text("csr"));

        // A new key and the chain for the old one at once: whichever is first, nothing is half done.
        var chain = _made.Answer(both[0].Text("csr"));
        var asking = AskAsync(newKey: true);
        var sent = await SendAsync(both[0], chain);
        var asked = await asking;
        Assert.Equal(HttpStatusCode.Created, asked.Status);
        var now = await GetAsync();
        Assert.Equal(asked.Text("requestId"), now.Body.GetProperty("pending").GetProperty("requestId").GetString());
        Assert.Equal(sent.Status == HttpStatusCode.OK ? "ok" : "pending", now.Text("state"));
        Assert.Contains(sent.Status, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });

        // The same Idempotency-Key gets the same answer, without a new key.
        var keyed = await AskAsync("two", newKey: true, idempotencyKey: "k1");
        var replayed = await AskAsync("two", newKey: true, idempotencyKey: "k1");
        Assert.Equal((HttpStatusCode.Created, true, keyed.Text("csr")), (replayed.Status, replayed.Replayed, replayed.Text("csr")));

        // The change was made but its answer wasn't kept: ask again with a new Idempotency-Key and newKey false.
        await _factory.UpdateAsync(db => db.IdempotencyKeys.Where(k => k.Key == "k1").ExecuteUpdateAsync(k => k.SetProperty(x => x.Status, 0), Ct));
        Assert.Equal((HttpStatusCode.Conflict, "idempotency.answer-lost"), Of(await AskAsync("two", newKey: true, idempotencyKey: "k1")));
        Assert.Equal(keyed.Text("csr"), (await AskAsync("two", idempotencyKey: "k2")).Text("csr"));
    }

    [Fact]
    public async Task No_private_key_shows_up_anywhere()
    {
        var asked = await AskAsync(idempotencyKey: "one");
        await SendAsync(asked, _made.Answer(asked.Text("csr")));
        var renewal = await AskAsync(newKey: true, idempotencyKey: "two");
        await SendAsync(renewal, "nonsense");
        await SendAsync(renewal, _made.Answer(renewal.Text("csr")));
        await AskAsync(idempotencyKey: "three");
        await GetAsync();
        await CallAsync(HttpMethod.Get, "certificates");

        var files = _factory.Services.GetRequiredService<CertificateFiles>();
        var keys = files.List().Select(file => files.ReadKey(file)!).ToList();
        Assert.Equal(3, keys.Count);
        var stored = await _factory.QueryAsync(db => db.IdempotencyKeys.Select(k => k.Body).ToListAsync(Ct));
        Assert.Equal(3, stored.Count(body => body!.Contains("csr", StringComparison.Ordinal)));
        var text = string.Join('\n', stored) + _answers + string.Join('\n', _factory.Logs.Entries.Select(e => e.Message)) +
            string.Join('\n', await _factory.QueryAsync(db => db.AuditLog.Select(a => a.Detail).ToListAsync(Ct)));
        foreach (var key in keys)
        {
            var pem = PemEncoding.WriteString("PRIVATE KEY", key);
            Assert.DoesNotContain(MadeCertificates.Traces(pem), trace => text.Contains(trace, StringComparison.Ordinal));
            Assert.DoesNotContain(Convert.ToHexString(key.AsSpan(36, 32)), text, StringComparison.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(_data.Path, "*", SearchOption.AllDirectories))
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy, Ct);
                Assert.Equal(-1, copy.ToArray().AsSpan().IndexOf(key.AsSpan(36, 32)));
                Assert.DoesNotContain(MadeCertificates.Traces(pem), trace => Encoding.Latin1.GetString(copy.ToArray()).Contains(trace, StringComparison.Ordinal));
            }
        }

        Assert.DoesNotContain("PRIVATE KEY", text, StringComparison.Ordinal);
        Assert.DoesNotContain(HomePort.Web.Backups.BackupArchive.CollectFiles(_data.Path, includeKeyRing: true), file => file.Source.StartsWith(TlsFolder, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Only_riggings_token_changes_anything_and_only_what_it_owns()
    {
        var asked = await AskAsync();
        await SendAsync(asked, _made.Answer(asked.Text("csr")));
        await SettingsAsync(settings => settings.Items.Add(new StoredCertificate
        {
            Id = "ours",
            Owner = "homeport",
            Pending = new CertificateRequested { Id = "cr_ours", File = CertificateFiles.NewName(), Names = ["example.com"], Expires = DateTime.UtcNow.AddYears(1) },
        }));
        var ours = await GetAsync("ours");
        Assert.Equal("homeport", ours.Text("owner"));
        Assert.Equal((HttpStatusCode.Forbidden, "owner.not-yours"), Of(await AskAsync("ours", newKey: true)));
        Assert.Equal((HttpStatusCode.Forbidden, "owner.not-yours"), Of(await CallAsync(HttpMethod.Put, "certificates/requests/cr_ours/chain", new { chain = "x" })));
        Assert.Equal((HttpStatusCode.Forbidden, "owner.not-yours"), Of(await DeleteAsync("ours", ours.ETag)));

        // Reading isn't changing, "read" isn't enough for either, and neither is every other scope together that a service may have.
        _token = await TokenAsync(AgentScopes.CertificatesRead);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync()).Status);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), Of(await AskAsync("more")));
        _token = await TokenAsync([.. AgentScopes.Names.Except([AgentScopes.CertificatesRead, AgentScopes.CertificatesWrite, AgentScopes.AdminHigh, AgentScopes.LogbookWrite,
            AgentScopes.SigninWrite, AgentScopes.AddressWrite])]);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), Of(await GetAsync()));
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), Of(await DeleteAsync("wildcard", "*")));

        _token = await TokenAsync(AgentScopes.CertificatesWrite);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), Of(await CallAsync(HttpMethod.Get, "certificates")));
        var can = await CallAsync(HttpMethod.Get, "gate/capabilities");
        Assert.Equal("""{"families":{"certificates":{"features":["requests"],"kinds":["public"]}}}""", can.Body.GetRawText());
        _token = await TokenAsync(AgentScopes.Read);
        Assert.Equal((HttpStatusCode.Forbidden, "auth.scope"), Of(await CallAsync(HttpMethod.Get, "gate/capabilities")));

        // Without a place for keys there's nothing to offer.
        _token = await TokenAsync(AgentScopes.GateRead);
        Directory.Delete(TlsFolder, recursive: true);
        await File.WriteAllTextAsync(TlsFolder, string.Empty, Ct);
        Assert.Equal("""{"families":{}}""", (await CallAsync(HttpMethod.Get, "gate/capabilities")).Body.GetRawText());
    }

    [Fact]
    public async Task Only_an_admin_who_confirms_on_the_page_gives_a_token_certificates_write()
    {
        await RequireConfirmationAsync(false);
        Assert.Null((await CreateAsync(AdminVia.Page, ApiToken.KindService, "rigging")).Error);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(AdminVia.Page, ApiToken.KindService, "ship")).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(AdminVia.Page, ApiToken.KindAgent, null)).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(AdminVia.Page, ApiToken.KindScript, null)).Error?.Code);
        Assert.Equal("token.high-needs-page", (await CreateAsync(AdminVia.CommandLine, ApiToken.KindService, "rigging")).Error?.Code);
        Assert.Equal("token.high-needs-page", (await CreateAsync(AdminVia.SetupToken, ApiToken.KindService, "rigging")).Error?.Code);

        await RequireConfirmationAsync(true);
        Assert.Equal("token.high-needs-2fa", (await CreateAsync(AdminVia.Page, ApiToken.KindService, "rigging")).Error?.Code);
    }

    [Fact]
    public async Task New_names_always_alert_and_a_renewal_can_be_switched_off()
    {
        var alerts = new List<SecurityAlert>();
        var settings = new SecurityAlertSettings { Certificate = false };
        var asked = await AskAsync();
        await SendAsync(asked, _made.Answer(asked.Text("csr")));
        var renewal = await AskAsync();
        await SendAsync(renewal, _made.Answer(renewal.Text("csr")));
        await _factory.QueryAsync(async db =>
        {
            var scan = new ScanContext(db, settings, new FailedSignInCounter(), alerts.Add, new SecurityAlertState());
            foreach (var entry in await db.AuditLog.Where(a => a.Action.StartsWith("certificate.")).OrderBy(a => a.Id).ToListAsync(Ct))
            {
                await AuditAlerts.ClassifyAsync(scan, entry, Ct);
            }

            return 0;
        });
        Assert.Equal([true, false], alerts.Select(alert => alert.Always || settings.IsOn(alert.Event)));
        Assert.All(alerts, alert => Assert.StartsWith("Rigging (API token ", alert.Text, StringComparison.Ordinal));
    }

    private Task HttpsAsync(HttpsState state) => _factory.UpdateAsync(db =>
        new SettingsStore(db, TimeProvider.System).SaveAsync(HttpsSettings.Section, new HttpsSettings { State = state }, Ct));

    // Asks and sends, valid for 90 days from the test's clock.
    private async Task<string> MakeAsync(string id, params string[] names)
    {
        var asked = await AskAsync(id, names: names.Length > 0 ? names : null);
        var days = (int)(_clock.GetUtcNow() - DateTimeOffset.UtcNow).TotalDays;
        return (await SendAsync(asked, _made.Answer(asked.Text("csr"), days: days + 90))).ETag!;
    }

    private static (HttpStatusCode, string?) Of(Answer answer) => (answer.Status, answer.Code);

    private static List<string> Pem(string chain) =>
        [.. chain.Split("-----END CERTIFICATE-----", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part => part + "\n-----END CERTIFICATE-----\n")];

    private static string Fingerprint(string chain)
    {
        using var certificate = X509Certificate2.CreateFromPem(chain);
        return Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
    }

    private List<string> KeyFiles() => Directory.Exists(TlsFolder) ? [.. Directory.EnumerateFiles(TlsFolder)] : [];

    private async Task<int> StoredChainAsync() =>
        _factory.Services.GetRequiredService<CertificateFiles>().ReadChain((await SettingsAsync()).Items[0].Current!.File).Count;

    private Task<Answer> AskAsync(string id = "wildcard", bool newKey = false, string[]? names = null, string? idempotencyKey = null) =>
        CallAsync(HttpMethod.Post, "certificates/requests", new { id, names = names ?? Names, newKey }, idempotencyKey: idempotencyKey);

    private Task<Answer> SendAsync(Answer asked, string chain) => CallAsync(HttpMethod.Put, $"certificates/requests/{asked.Text("requestId")}/chain", new { chain });

    private Task<Answer> GetAsync(string id = "wildcard") => CallAsync(HttpMethod.Get, "certificates/" + id);

    private Task<Answer> DeleteAsync(string what, string? ifMatch) => CallAsync(HttpMethod.Delete, "certificates/" + what, ifMatch: ifMatch);

    private async Task<Answer> CallAsync(HttpMethod method, string path, object? body = null, string? ifMatch = null, string? idempotencyKey = null)
    {
        _token ??= await TokenAsync(AgentScopes.CertificatesRead, AgentScopes.CertificatesWrite);
        using var request = new HttpRequestMessage(method, "/api/admin/v1/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Content = body is null ? null : JsonContent.Create(body);
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        using var response = await _client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        lock (_answers)
        {
            _answers.AppendLine(text);
        }

        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text), response.Headers.ETag?.ToString(), response.Headers.Contains("Idempotency-Replayed"));
    }

    private async Task<string> TokenAsync(params string[] scopes)
    {
        await RequireConfirmationAsync(false);
        var (token, error) = await CreateAsync(AdminVia.Page, ApiToken.KindService, "rigging", scopes);
        Assert.Null(error);
        return token!.Token;
    }

    private async Task<(ApiTokenRules.NewApiToken? Token, AdminError? Error)> CreateAsync(AdminVia via, string kind, string? owns, params string[] scopes)
    {
        var admin = await _factory.QueryAsync(db => db.Users.FirstOrDefaultAsync(u => u.Username == "alex", Ct)) ?? await _factory.AddUserAsync("alex", GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var call = new AdminCall(scope.ServiceProvider, Confirmed.Caller(scope.ServiceProvider, admin), via);
        return await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest("script", 30, scopes.Length == 0 ? [AgentScopes.CertificatesWrite] : scopes)
        {
            Kind = kind,
            AgentName = "Rigging on my-nas",
            OwnerScope = owns,
            ForUser = admin.Username,
        }, Ct);
    }

    private async Task RequireConfirmationAsync(bool required)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = required }, Ct);
    }

    private async Task<CertificateSettings> SettingsAsync(Action<CertificateSettings>? change = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, Ct);
        if (change is not null)
        {
            change(settings);
            await store.SaveAsync(CertificateSettings.Section, settings, Ct);
        }

        return settings;
    }
}
