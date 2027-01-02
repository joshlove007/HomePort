using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Web.Logbook;

namespace HomePort.Tests.Logbook;

/// <summary>
/// Writes <c>docs/vectors/events-v1.json</c> (docs/logbook-events.md §11). What each case expects is written here from the
/// contract; <see cref="LogbookVectorTests"/> checks HomePort agrees. Set <c>HOMEPORT_WRITE_VECTORS=1</c> and run this
/// class to write it again: the keys are kept and the signatures (which are randomised) change.
/// </summary>
public sealed class LogbookVectorWriter
{
    private const string HomeportId = "5d1c0e9a7b3f4e2d8c6a1b0f9e8d7c6b";
    private const string InstallA = "3f9e2c7a41b84d0c9e5f1a2b3c4d5e6f";
    private const string InstallB = "8b1d4f6a0c2e4a9bb7d3e5f1a2c4d6e8";
    private const string InstallShip = "c0ffee00c0ffee00c0ffee00c0ffee00";
    private const string InstallNew = "0f1e2d3c4b5a69788796a5b4c3d2e1f0";
    private const string SourceA = "rigging://" + InstallA;
    private const string Events = "/api/admin/v1/logbook/events";
    private const string Sources = "/api/admin/v1/logbook/sources";
    // No sender's catalogue defines a test type, so every sender's parser takes it as unknown.
    private const string Unknown = "io.rigging.test.unknown.v1";
    private const string AdminGroup = "io.rigging.test.admingroup.v1";

    private static readonly DateTime Start = new(2026, 12, 22, 14, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Received = Start.AddSeconds(10);
    private static readonly DateTime Happened = Start.AddMilliseconds(5123);

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, ECDsa> _keys = new(StringComparer.Ordinal);
    private readonly JsonArray _cases = [];
    private JsonObject _case = [];
    private int _ids;

    [Fact]
    public void Writes_the_vectors()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HOMEPORT_WRITE_VECTORS") is { Length: > 0 }, "Set HOMEPORT_WRITE_VECTORS to write the vectors.");
        LoadKeys();
        Valid();
        Weakened();
        UnknownTypes();
        Signatures();
        Binding();
        StrictParsing();
        Requests();
        Registration();
        StateAndTime();
        Rotation();

        var file = new JsonObject
        {
            ["contract"] = "logbook-events 1.1",
            ["warning"] = "TEST KEYS ONLY. These private keys are public. Never use them anywhere but tests.",
            ["words"] = new JsonObject
            {
                ["file"] = "pairing-words.txt",
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(LogbookVectorFile.Folder, "pairing-words.txt")))),
            },
            ["homeportId"] = HomeportId,
            ["keys"] = new JsonArray([.. _keys.Select(k => (JsonNode)new JsonObject
            {
                ["name"] = k.Key,
                ["spki"] = Convert.ToBase64String(k.Value.ExportSubjectPublicKeyInfo()),
                ["pkcs8"] = Convert.ToBase64String(k.Value.ExportPkcs8PrivateKey()),
                ["keyId"] = KeyId(k.Key),
            })]),
            ["tokens"] = Tokens(),
            ["registrations"] = Registrations(),
            ["cases"] = _cases,
            ["links"] = Links(),
            ["untrusted"] = Untrusted(),
        };
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
        File.WriteAllText(LogbookVectorFile.Path, file.ToJsonString(options) + "\n");
    }

    private void Valid()
    {
        Case("valid-heartbeat", "A heartbeat is accepted; it isn't a Logbook entry.", ["rigging-a"]);
        Accept(Body(LogbookEvent.HeartbeatType, "info", new JsonObject { ["queued"] = 3 }), known: true);

        Case("valid-events-dropped", "A loss report is accepted.", ["rigging-a"]);
        Accept(Body(LogbookEvent.DroppedType, "warning",
            JsonNode.Parse("""{"dropped":{"info":4,"warning":0,"alert":1},"since":"2026-12-22T13:00:00.000Z"}""")!.AsObject()), known: true);

        Case("valid-unknown-type", "An unknown type with a valid envelope is accepted and stored generically.", ["rigging-a"]);
        Accept(Body(Unknown, "info", new JsonObject { ["host"] = "nas" }, subject: "host/9a1c3e5f7b2d4a6c8e0f"));

        Case("alert-notified", "An alert is raised as a security alert.", ["rigging-a"]);
        Accept(Body(Unknown, "alert", []), notified: true);

        Case("alert-delivered-by-source", "An alert the source already delivered is kept, not sent again.", ["rigging-a"]);
        Accept(Body(Unknown, "alert", [], delivered: true), notified: false);

        Case("critical-delivered-by-source", "An A/B exception the source emailed is kept, not sent again.", ["rigging-a"]);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0", delivered: true), notified: false);

        Case("critical-from-a-banner", "An A/B exception without delivered is sent as a critical alert.", ["rigging-a"]);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0"), notified: true);

        Case("critical-with-the-switch-off", "A critical event ignores the kind's alerts switch; an ordinary one doesn't.", ["rigging-a"], alertsOff: ["rigging"]);
        Accept(Body(Unknown, "alert", [], subject: "host/1"), notified: false);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0"), notified: true);

        Case("critical-past-the-hourly-limit", "After 10 ordinary alerts in the hour, the next one is held back and a critical one still goes.", ["rigging-a"]);
        for (var i = 1; i <= 10; i++)
        {
            Accept(Body(Unknown, "alert", [], subject: "host/" + i.ToString(CultureInfo.InvariantCulture)), notified: true);
        }

        Accept(Body(Unknown, "alert", [], subject: "host/11"), notified: false);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0"), notified: true);

        Case("critical-integration", "critical may be \"integration\".", ["rigging-a"]);
        Accept(Body("io.rigging.test.pairing.v1", "alert", [], critical: "integration"), notified: true);

        Case("duplicate-keeps-the-first", "The same id first without and then with delivered: a duplicate, and the first stays.", ["rigging-a"]);
        var id = NextId();
        Accept(Body(Unknown, "alert", [], id: id), notified: true);
        Send(Body(Unknown, "alert", [], id: id, delivered: true), Status("duplicate"));

        Case("whitespace-and-order", "Members in another order, with whitespace.", ["rigging-a"]);
        Accept($$"""
            {
              "data": { "a": [ 1, "b" ] },
              "severity": "info",
              "datacontenttype": "application/json",
              "time": "{{Time(Happened)}}",
              "type": "{{Unknown}}",
              "source": "{{SourceA}}",
              "id": "{{NextId()}}",
              "specversion": "1.0"
            }
            """);

        Case("data-eight-levels-deep", "data may nest 8 levels.", ["rigging-a"]);
        Accept(Body(Unknown, "info", Nested(8)));

        Case("content-type-charset", "charset=utf-8 is the only parameter allowed.", ["rigging-a"]);
        Send(Body(Unknown, "info", []), Status("accepted"), contentType: "application/cloudevents+json; charset=UTF-8", accepted: true);

        Case("body-of-16384-bytes", "The largest body HomePort takes.", ["rigging-a"]);
        Accept(Sized(16_384));

        Case("names-and-untrusted-text", "A name of 64 and untrusted text of 128 code points, with non-ASCII letters.", ["rigging-a"]);
        Accept(Body(Unknown, "info", new JsonObject
        {
            ["name"] = new string('n', 64),
            ["container"] = new JsonObject { ["untrusted"] = new string('é', 127) + "Ł" },
        }));

        Case("event-time-window-edges", "received - 7 days and received + 5 minutes are both inside the window.", ["rigging-a"]);
        Accept(Body(Unknown, "info", [], time: Received.AddDays(-7)));
        Accept(Body(Unknown, "info", [], time: Received.AddMinutes(5)));

        Case("heartbeat-window-edges", "A heartbeat's window is 5 minutes either way.", ["rigging-a"]);
        Accept(Heartbeat(Received.AddMinutes(-5)), known: true);
        Accept(Heartbeat(Received.AddMinutes(5)), known: true);

        Case("link-into-the-source", "data.link is added to the approved sourceUrl; one that breaks the rules is dropped, not the event.", ["rigging-a"]);
        Accept(Body(Unknown, "info", new JsonObject { ["link"] = "/hosts/9a1c3e5f7b2d4a6c8e0f" }), link: "https://rigging.example.com/hosts/9a1c3e5f7b2d4a6c8e0f");
        Accept(Body(Unknown, "info", new JsonObject { ["link"] = "//elsewhere.example.com" }));
    }

    private void Weakened()
    {
        // The subject is the setting's fixed name, unless a case says otherwise.
        string Event(JsonObject data, string severity = "alert", string? critical = null, bool delivered = false) =>
            Body(LogbookEvent.WeakenedType, severity, data, data["setting"]?.GetValue<string>(), critical, delivered);
        string About(string? subject) => Body(LogbookEvent.WeakenedType, "alert", Change(), subject);

        Case("valid-security-weakened", "A weakened security setting is an alert whose subject is the setting's fixed name.", ["rigging-a"]);
        Accept(Event(Change()), notified: true, known: true);

        Case("security-weakened-without-by", "Read from the configuration, so without by, and the same word before and after.", ["rigging-a"]);
        Accept(Event(Change(by: null, before: "listed", after: "listed")), notified: true, known: true);

        Case("security-weakened-delivered", "The source already delivered it.", ["rigging-a"]);
        Accept(Event(Change(), delivered: true), notified: false, known: true);

        Case("security-weakened-longest", "Words of 64 characters and a name of 64 code points.", ["rigging-a"]);
        var longest = new string('a', 64);
        Accept(Event(Change(longest, string.Concat(Enumerable.Repeat("\U0001F600", 64)), longest, longest)), notified: true, known: true);

        Case("security-weakened-per-setting", "Two settings within an hour are both notified; the first one again is held.", ["rigging-a"]);
        Accept(Event(Change()), notified: true, known: true);
        Accept(Event(Change("confirm-its-you", before: "second-step", after: "password")), notified: true, known: true);
        Accept(Event(Change()), notified: false, known: true);

        Case("strict-security-weakened", "An alert without critical, and just its members.", ["rigging-a"]);
        Invalid(Event(Change(), severity: "warning"), "logbook");
        Invalid(Event(Change(), critical: "tier0"), "logbook");
        foreach (var missing in new[] { "setting", "before", "after" })
        {
            var data = Change();
            data.Remove(missing);
            Invalid(Body(LogbookEvent.WeakenedType, "alert", data, "trusted-proxies"), "logbook");
        }

        var extra = Change();
        extra["link"] = "/settings";
        Invalid(Event(extra), "logbook");

        Case("strict-security-weakened-subject", "The subject is exactly the setting: never missing, another setting, or with anything added.", ["rigging-a"]);
        foreach (var subject in new[] { null, "confirm-its-you", "setting/trusted-proxies", "trusted-proxies/1", "trusted-proxies-", "trusted" })
        {
            Invalid(About(subject), "logbook");
        }

        Case("strict-security-weakened-words", "Fixed words: strings of letters joined by single hyphens, 64 at most. by is a plain string of 1 to 64 code points, never untrusted text.", ["rigging-a"]);
        foreach (var word in new[] { "", new string('a', 65), "proxy2", "a.b", "a b", "Any", "-any", "any-", "a--b", "any\n" })
        {
            Invalid(Event(Change(after: word)), "logbook");
        }

        Invalid(Event(Change(setting: "192.0.2.1")), "logbook");
        Invalid(Event(Change(before: "192.0.2.1")), "logbook");
        foreach (var value in new[] { "1", "true", "{\"untrusted\":\"any\"}" })
        {
            Invalid(Event(Change()).Replace("\"after\":\"any\"", "\"after\":" + value, StringComparison.Ordinal), "logbook");
        }

        Invalid(Event(Change()).Replace("\"by\":\"alex\"", "\"by\":{\"untrusted\":\"alex\"}", StringComparison.Ordinal), "logbook");
        Invalid(Event(Change(by: string.Empty)), "logbook");
        Invalid(Event(Change(by: new string('n', 65))), "logbook");
    }

    private static JsonObject Change(string setting = "trusted-proxies", string? by = "alex", string before = "none", string after = "any")
    {
        var data = new JsonObject { ["setting"] = setting, ["before"] = before, ["after"] = after };
        if (by is not null)
        {
            data["by"] = by;
        }

        return data;
    }

    private void UnknownTypes()
    {
        Case("unknown-newer-version", "A newer version of a known type skips its schema.", ["rigging-a"]);
        Accept(Body("io.logbook.events.dropped.v2", "info", new JsonObject { ["something"] = "new" }));

        Case("unknown-type-still-strict", "An unknown type still keeps every envelope rule, inside data too.", ["rigging-a"]);
        var head = Unknown;
        Invalid(Body(head, "info", []).Replace("\"data\":{}", "\"data\":{\"a\":1,\"a\":2}", StringComparison.Ordinal), null);
        Invalid(Body(head, "info", []).Replace("\"data\":{}", "\"data\":{\"\\u0061\":1}", StringComparison.Ordinal), null);
        Invalid(Body(head, "info", []).Replace("\"data\":{}", "\"data\":{\"a\":1.5}", StringComparison.Ordinal), null);
        Invalid(Body(head, "info", []).Replace("\"data\":{}", "\"data\":{\"a\":null}", StringComparison.Ordinal), null);
        Invalid(Body(head, "info", Nested(9)), null);
    }

    private void Signatures()
    {
        Case("signature-tampered", "A changed byte breaks the signature.", ["rigging-a"]);
        var body = Body(Unknown, "info", new JsonObject { ["host"] = "nas" });
        Send(body.Replace("nas", "nat", StringComparison.Ordinal), Problem(400, "bad-signature"), header: Header("test-key-a", "logbook/event/v1\n", body), signedWith: null);

        Case("signature-by-another-key", "A key that isn't the registration's.", ["rigging-a"]);
        Send(Body(Unknown, "info", []), Problem(400, "bad-signature"), key: "test-key-f");

        Case("signature-by-another-registrations-key", "Another registration's key doesn't work with this token.", ["rigging-a", "rigging-b"]);
        Send(Body(Unknown, "info", []), Problem(400, "bad-signature"), key: "test-key-b");

        Case("signature-with-the-rotation-tag", "A rotation signature never passes as an event.", ["rigging-a"]);
        body = Body(Unknown, "info", []);
        Send(body, Problem(400, "bad-signature"), header: Header("test-key-a", "logbook/key-rotation/v1\n", body), signedWith: null);

        Case("event-tag-sent-as-a-rotation", "An event signature never passes as a rotation.", ["rigging-a"]);
        var rotation = RotationBody("test-key-a", "test-key-f", 1, Received);
        Rotate(rotation, Problem(400, "bad-signature"), header: Header("test-key-a", "logbook/event/v1\n", rotation), signedWith: null);

        Case("signature-header-malformed", "Exactly one header, both parameters in order, canonical base64url.", ["rigging-a"]);
        body = Body(Unknown, "info", []);
        var good = Header("test-key-a", "logbook/event/v1\n", body);
        var keyid = good[..good.IndexOf(", ", StringComparison.Ordinal)];
        var sig = good[(good.IndexOf(", ", StringComparison.Ordinal) + 2)..];
        foreach (var header in new[] { null, keyid, good + ", x=\"1\"", sig + ", " + keyid, keyid + ",  " + sig, NonCanonical(good) })
        {
            Send(body, Problem(400, "bad-signature"), header: header, signedWith: null, noHeader: header is null);
        }

        Send(body, Problem(400, "bad-signature"), header: good, signedWith: null, twice: true);

        Case("draining-key-past-its-cutoff", "The old key only signs events from before the rotation.", ["rigging-draining"]);
        Send(Body(Unknown, "info", [], time: Start.AddMinutes(-4)), Status("accepted"), key: "test-key-a", accepted: true);
        Send(Body(Unknown, "info", [], time: Happened), Problem(400, "bad-signature"), key: "test-key-a");
    }

    private void Binding()
    {
        Case("register-another-kinds-source", "A rigging token can't register a ship source.", []);
        Register("rigging-token-2", Registration("ship://" + InstallNew, "test-key-f"), Problem(400, "source-mismatch"));

        Case("event-from-another-kinds-source", "The source must be the registration's.", ["rigging-a"]);
        Send(Body("io.rigging.test.unknown.v1", "info", [], source: "ship://" + InstallA), Problem(400, "source-mismatch"));

        Case("another-kinds-namespace", "A sender only sends its own types and the shared ones; checked before the source.", ["rigging-a"]);
        Invalid(Body("io.ship.test.unknown.v1", "info", [], source: "ship://" + InstallA), null);
        Invalid(Body("io.ship.password.changed.v1", "alert", []), null);

        Case("external-token", "A token whose owner isn't a sender kind is refused.", []);
        Send(Body(Unknown, "info", []), Problem(403, "auth.scope"), token: "external-token");

        Case("status-of-another-kinds-source", "A token only reads its own kind's source.", ["rigging-a", "ship-a"]);
        Get($"{Sources}/{InstallShip}", Problem(404, "not-found"));
    }

    private void StrictParsing()
    {
        Case("strict-names", "Names are plain and never twice.", ["rigging-a"]);
        Invalid(Body(Unknown, "info", []).Replace("\"severity\":\"info\"", "\"severity\":\"info\",\"severity\":\"info\"", StringComparison.Ordinal), null);
        Invalid(Body(LogbookEvent.HeartbeatType, "info", new JsonObject { ["queued"] = 0 })
            .Replace("\"queued\":0", "\"queued\":0,\"queued\":0", StringComparison.Ordinal), "logbook");
        Invalid(Body(Unknown, "info", []).Replace("\"id\":", "\"\\u0069d\":", StringComparison.Ordinal), null);
        Invalid(Body(Unknown, "info", []).Replace("\"data\":{}", "\"data\":{},\"extra\":\"x\"", StringComparison.Ordinal), null);
        Invalid(Body(Unknown, "info", []).Replace("\"data\":{}", "\"data\":{},\"subject\":null", StringComparison.Ordinal), null);

        Case("strict-known-data", "A known type's data has just its members.", ["rigging-a"]);
        Invalid(Body(LogbookEvent.HeartbeatType, "info", new JsonObject { ["queued"] = 0, ["more"] = 1 }), "logbook");
        Invalid(Body(LogbookEvent.HeartbeatType, "info", []), "logbook");
        Invalid(Body(LogbookEvent.HeartbeatType, "warning", new JsonObject { ["queued"] = 0 }), "logbook");

        Case("strict-forms", "Attributes in their exact form.", ["rigging-a"]);
        Invalid(Body(Unknown, "info", [], id: "0123456789ABCDEF0123456789ABCDEF"), null);
        foreach (var time in new[] { "2026-12-22T14:30:05.123+00:00", "2026-12-22T14:30:05Z", "2026-02-30T14:30:05.123Z" })
        {
            Invalid(Body(Unknown, "info", []).Replace(Time(Happened), time, StringComparison.Ordinal), null);
        }

        Invalid(Body(Unknown, "info", []).Replace("\"specversion\":\"1.0\"", "\"specversion\":\"0.3\"", StringComparison.Ordinal), null);
        Invalid(Body(Unknown, "info", []).Replace("application/json", "text/plain", StringComparison.Ordinal), null);
        Invalid(Body(Unknown, "critical", []), null);

        Case("strict-numbers", "Only plain integers up to 2147483647.", ["rigging-a"]);
        foreach (var number in new[] { "1.0", "1e2", "-0", "01", "2147483648" })
        {
            Invalid(Body(Unknown, "info", []).Replace("\"data\":{}", $"\"data\":{{\"a\":{number}}}", StringComparison.Ordinal), null);
        }

        Case("strict-text", "UTF-8 without a byte order mark or lone surrogates.", ["rigging-a"]);
        var text = Encoding.UTF8.GetBytes(Body(Unknown, "info", new JsonObject { ["a"] = "?" }));
        var at = Array.IndexOf(text, (byte)'?');
        Invalid([.. text[..at], 0xFF, .. text[(at + 1)..]], null);
        Invalid([.. text[..at], 0xED, 0xA0, 0x80, .. text[(at + 1)..]], null);
        Invalid(Body(Unknown, "info", []).Replace("\"data\":{}", "\"data\":{\"a\":\"\\ud800\"}", StringComparison.Ordinal), null);
        Invalid([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Body(Unknown, "info", []))], null);

        Case("strict-delivered", "delivered is only \"source\".", ["rigging-a"]);
        foreach (var value in new[] { "\"homeport\"", "\"Source\"", "\"\"", "true" })
        {
            Invalid(Body(Unknown, "alert", []).Replace("\"data\":{}", $"\"data\":{{}},\"delivered\":{value}", StringComparison.Ordinal), null);
        }

        Case("strict-critical", "critical is \"integration\" or \"tier0\", on an alert only.", ["rigging-a"]);
        foreach (var value in new[] { "\"tier-0\"", "\"Tier0\"", "\"\"", "true" })
        {
            Invalid(Body(Unknown, "alert", []).Replace("\"data\":{}", $"\"data\":{{}},\"critical\":{value}", StringComparison.Ordinal), null);
        }

        Invalid(Body(Unknown, "warning", [], critical: "tier0"), null);
        Invalid(Body(Unknown, "info", [], critical: "tier0"), null);
    }

    private void Requests()
    {
        Case("too-large", "Size is checked first, before the token.", ["rigging-a"]);
        Send(Sized(16_385), Problem(413, "request.too-large"), token: null);

        Case("content-type", "Another type, another parameter, a trailing semicolon or compression.", ["rigging-a"]);
        foreach (var contentType in new[] { "application/json", "application/cloudevents+json; boundary=x", "application/cloudevents+json;" })
        {
            Send(Body(Unknown, "info", []), Problem(415, "request.media-type"), contentType: contentType);
        }

        Send(Body(Unknown, "info", []), Problem(415, "request.media-type"), encoding: "gzip");

        Case("no-working-token", "No token, or one that was revoked.", ["rigging-a"]);
        Send(Body(Unknown, "info", []), Problem(401, null), token: null);
        Send(Body(Unknown, "info", []), Problem(401, null), token: "revoked-token");

        Case("wrong-scope", "A token without logbook:write.", ["rigging-a"]);
        Send(Body(Unknown, "info", []), Problem(403, "auth.scope"), token: "reader-token");

        Case("over-the-token-limit", "The per-token limit comes before the scope check.", []);
        var body = Body(Unknown, "info", []);
        Send(body, Problem(403, "auth.scope"), token: "reader-token", repeat: LogbookLimits.Burst);
        Send(body, Problem(429, "rate-limited"), token: "reader-token");

        Case("revoke-own-token", "A source revokes its token; then it's refused.", ["rigging-a"]);
        Delete(new JsonObject { ["status"] = 204 });
        Delete(Problem(401, null));
        Send(Body(Unknown, "info", []), Problem(401, null));
    }

    private void Registration()
    {
        var fresh = "rigging://" + InstallNew;
        Case("register-and-repeat", "A repeat answers the same; anything else for this token is refused.", []);
        Register("rigging-token-2", Registration(fresh, "test-key-f"), Registered(201, fresh, "pending", "test-key-f", 0));
        Register("rigging-token-2", Registration(fresh, "test-key-f", name: "Another name"), Registered(200, fresh, "pending", "test-key-f", 0));
        Register("rigging-token-2", Registration(fresh, "test-key-g"), Problem(409, "already-registered"));

        Case("register-a-used-key", "A key is never registered twice.", ["rigging-a"]);
        Register("rigging-token-2", Registration(fresh, "test-key-a"), Problem(409, "key-reused"));

        Case("register-a-taken-source", "A live registration keeps its source.", ["rigging-a"]);
        Register("rigging-token-2", Registration(SourceA, "test-key-f"), Problem(409, "source-taken"));

        Case("register-after-the-token-ended", "A registration whose token ended doesn't keep the source.", ["rigging-old"]);
        Register("rigging-token-2", Registration(SourceA, "test-key-f"), Registered(201, SourceA, "pending", "test-key-f", 0));

        Case("register-with-a-revoked-registration", "A revoked source's token can't register again.", ["rigging-revoked"]);
        Register("rigging-token", Registration(SourceA, "test-key-f"), Problem(403, "source-revoked"));

        Case("register-malformed", "Members missing, extra or not in their exact form.", []);
        var good = JsonNode.Parse(Registration(fresh, "test-key-f"))!.AsObject();
        var broken = new List<JsonObject>();
        void Broken(string member, JsonNode? value)
        {
            var copy = good.DeepClone().AsObject();
            if (value is null)
            {
                copy.Remove(member);
            }
            else
            {
                copy[member] = value;
            }

            broken.Add(copy);
        }

        Broken("name", null);
        Broken("extra", "x");
        Broken("name", 5);
        Broken("name", new string('n', 65));
        Broken("publicKey", "bm90IGEga2V5");
        Broken("source", "rigging://" + InstallNew.ToUpperInvariant());
        foreach (var url in new[] { "https://rigging.example.com:443", "https://rigging.example.com/", "https://Rigging.example.com", "http://rigging.example.com", "https://192.168.01.20" })
        {
            Broken("sourceUrl", url);
        }

        foreach (var registration in broken)
        {
            Register("rigging-token-2", registration.ToJsonString(Compact), Problem(400, "invalid-envelope"));
        }
    }

    private void StateAndTime()
    {
        Case("unregistered", "A token without a registration.", []);
        Send(Body(Unknown, "info", []), Problem(403, "source-unregistered"), token: "rigging-token-2");

        Case("pending", "Events wait for approval.", ["rigging-pending"]);
        Send(Body(Unknown, "info", []), Problem(403, "source-pending"));

        Case("revoked", "A revoked source is refused.", ["rigging-revoked"]);
        Send(Body(Unknown, "info", []), Problem(403, "source-revoked"));

        Case("too-old-and-time-ahead", "Outside the window.", ["rigging-a"]);
        Send(Body(Unknown, "info", [], time: Received.AddDays(-7).AddMilliseconds(-1)), Problem(400, "too-old"));
        Send(Body(Unknown, "info", [], time: Received.AddMinutes(5).AddMilliseconds(1)), Problem(409, "time-ahead"));
        Send(Heartbeat(Received.AddMinutes(-5).AddMilliseconds(-1)), Problem(400, "too-old"));

        Case("sent-twice", "The same id is a duplicate.", ["rigging-a"]);
        var body = Body(Unknown, "info", []);
        Accept(body);
        Send(body, Status("duplicate"));

        Case("resent-after-the-window", "A recorded event is a duplicate even after its window; a new one that old is too-old.", ["rigging-a"]);
        body = Body(Unknown, "info", []);
        Accept(body);
        var later = Happened.AddDays(7).AddMinutes(1);
        Send(body, Status("duplicate"), received: later);
        Send(Body(Unknown, "info", []), Problem(400, "too-old"), received: later);

        var record = new JsonObject { ["source"] = SourceA, ["id"] = NextId(), ["time"] = Time(Happened) };
        Case("store-full", "At its cap a source's new events wait; recorded ones are still duplicates.", ["rigging-a"], recordCap: 1, records: [record.DeepClone()]);
        Send(Body(Unknown, "info", []), Problem(503, "store-full"));
        Send(Body(Unknown, "info", [], id: record["id"]!.GetValue<string>()), Status("duplicate"));
        Accept(Heartbeat(Happened), known: true);

        Case("critical-reserve", "Critical events have their own reserve, freed as events leave the window.", ["rigging-a"],
            recordCap: 1, criticalReserve: 1, records: [record.DeepClone()]);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0"), notified: true);
        Send(Body(AdminGroup, "alert", [], critical: "tier0"), Problem(503, "critical-store-full"));
        later = Happened.AddDays(7).AddMinutes(1);
        Accept(Body(AdminGroup, "alert", [], critical: "tier0", time: later), notified: true, received: later);

        Case("heartbeat-twice", "A heartbeat id is kept for its window, across a restart; only a new one moves lastHeard.", ["rigging-a"]);
        var beat = Heartbeat(Happened);
        Accept(beat, known: true);
        Get($"{Sources}/{InstallA}", StatusOf("test-key-a", 0, Received), received: Received.AddSeconds(5));
        Send(beat, Status("duplicate"), received: Received.AddMinutes(1));
        Send(beat, Status("duplicate"), received: Happened.AddMinutes(5), restart: true);
        Get($"{Sources}/{InstallA}", StatusOf("test-key-a", 0, Received), received: Happened.AddMinutes(5));
    }

    private void Rotation()
    {
        Case("rotation-request-checks", "A rotation passes the same checks as an event before its own.", ["rigging-a"]);
        var rotation = RotationBody("test-key-a", "test-key-f", 1, Received);
        var header = Header("test-key-a", "logbook/key-rotation/v1\n", rotation);
        Rotate(rotation + new string(' ', 16_385 - rotation.Length), Problem(413, "request.too-large"), header: header, signedWith: null, token: null);
        Rotate(rotation, Problem(415, "request.media-type"), contentType: "application/cloudevents+json");
        Rotate(rotation, Problem(401, null), token: null);
        Rotate(rotation, Problem(401, null), token: "revoked-token");
        Rotate(rotation, Problem(403, "auth.scope"), token: "reader-token");
        Rotate(rotation, Problem(403, "source-unregistered"), token: "rigging-token-2");

        Case("rotation-while-pending", "A pending source can't rotate.", ["rigging-pending"]);
        Rotate(rotation, Problem(403, "source-pending"));

        Case("rotation-while-revoked", "A revoked source can't rotate.", ["rigging-revoked"]);
        Rotate(rotation, Problem(403, "source-revoked"));

        Case("rotation", "Each check of a rotation in turn, then the drain.", ["rigging-a", "rigging-b"]);
        Rotate(rotation, Problem(400, "bad-signature"), key: "test-key-b");
        var missing = JsonNode.Parse(rotation)!.AsObject();
        missing.Remove("expires");
        Rotate(missing.ToJsonString(Compact), Problem(400, "invalid-envelope"));
        Rotate(rotation.Replace(HomeportId, new string('0', 32), StringComparison.Ordinal), Problem(400, "invalid-envelope"));
        Rotate(RotationBody("test-key-b", "test-key-f", 1, Received), Problem(400, "source-mismatch"));
        Rotate(rotation, Problem(400, "source-mismatch"), installId: InstallB);
        Rotate(RotationBody("test-key-a", "test-key-f", 1, Received.AddMinutes(-6)), Problem(400, "rotation-expired"));
        Rotate(RotationBody("test-key-a", "test-key-f", 1, Received.AddMinutes(6)), Problem(400, "rotation-expired"));
        Rotate(RotationBody("test-key-a", "test-key-b", 1, Received), Problem(409, "key-reused"));
        Rotate(RotationBody("test-key-a", "test-key-f", 2, Received), Problem(409, "rotation-conflict"));
        var accepted = new JsonObject
        {
            ["status"] = 200,
            ["json"] = new JsonObject { ["keyId"] = KeyId("test-key-f"), ["generation"] = 1, ["oldKeyRetiresAt"] = Time(Received.AddMinutes(15)) },
        };
        header = Header("test-key-a", "logbook/key-rotation/v1\n", rotation);
        Rotate(rotation, accepted, header: header, signedWith: "test-key-a");
        Rotate(rotation, accepted.DeepClone().AsObject(), header: header, signedWith: "test-key-a");
        Rotate(RotationBody("test-key-f", "test-key-g", 2, Received), Problem(409, "rotation-in-progress"), key: "test-key-f");
        Rotate(RotationBody("test-key-f", "test-key-g", 2, Received), Problem(400, "bad-signature"), key: "test-key-a");
        Send(Body(Unknown, "info", []), Status("accepted"), key: "test-key-a", accepted: true);
        Rotate(rotation, accepted.DeepClone().AsObject(), header: header, signedWith: "test-key-a", received: Received.AddMinutes(16));
        Send(Body(Unknown, "info", []), Problem(400, "bad-signature"), key: "test-key-a", received: Received.AddMinutes(16));
    }

    private static JsonArray Tokens() =>
    [
        Token("rigging-token", "rigging"),
        Token("rigging-token-2", "rigging"),
        Token("rigging-token-3", "rigging"),
        Token("ship-token", "ship"),
        Token("external-token", "external"),
        Token("reader-token", "rigging", "read"),
        Token("revoked-token", "rigging", valid: false),
    ];

    private static JsonObject Token(string name, string owner, string scope = "logbook:write", bool valid = true) =>
        new() { ["name"] = name, ["owner"] = owner, ["scopes"] = new JsonArray(scope), ["valid"] = valid };

    private JsonArray Registrations() =>
    [
        Registered("rigging-a", "rigging-token", SourceA, "https://rigging.example.com", "approved", "test-key-a"),
        Registered("rigging-b", "rigging-token-3", "rigging://" + InstallB, "https://nas.example.com:8443", "approved", "test-key-b"),
        Registered("rigging-pending", "rigging-token", SourceA, "https://rigging.example.com", "pending", "test-key-a"),
        Registered("rigging-revoked", "rigging-token", SourceA, "https://rigging.example.com", "revoked", "test-key-a"),
        Registered("rigging-draining", "rigging-token", SourceA, "https://rigging.example.com", "approved", "test-key-c", "test-key-a", Start.AddMinutes(-3)),
        Registered("rigging-old", "revoked-token", SourceA, "https://rigging.example.com", "approved", "test-key-e"),
        Registered("ship-a", "ship-token", "ship://" + InstallShip, "https://192.168.1.20", "approved", "test-key-d"),
    ];

    private JsonObject Registered(string name, string token, string source, string url, string state, string key, string? draining = null, DateTime? cutoff = null) => new()
    {
        ["name"] = name,
        ["token"] = token,
        ["source"] = source,
        ["sourceUrl"] = url,
        ["state"] = state,
        ["currentKey"] = key,
        ["drainingKey"] = draining,
        ["drainingCutoff"] = cutoff is { } at ? Time(at) : null,
        ["generation"] = draining is null ? 0 : 1,
        // Of the key the registration was made with.
        ["words"] = LogbookKeys.PairingWords(HomeportId, source, url, _keys[draining ?? key].ExportSubjectPublicKeyInfo()),
    };

    private static JsonArray Links()
    {
        const string url = "https://rigging.example.com";
        var links = new JsonArray();
        foreach (var (link, ok) in new[]
                 {
                     ("/", true), ("/hosts/9a1c3e5f7b2d4a6c8e0f", true), ("/" + new string('a', 255), true), ("/" + new string('a', 256), false),
                     ("//host", false), ("/a//b", false), ("/a\\b", false), ("/a:b", false), ("/a b", false), ("/a\u0001", false),
                     ("/é", false), ("hosts/x", false), ("javascript:alert(1)", false), (string.Empty, false),
                 })
        {
            links.Add(new JsonObject { ["link"] = link, ["sourceUrl"] = url, ["href"] = ok ? url + link : null });
        }

        return links;
    }

    private static JsonArray Untrusted()
    {
        var cases = new JsonArray();
        foreach (var (text, ok) in new[]
                 {
                     ("postgres", true), ("Jösé's Łódź container", true), (new string('é', 128), true), (new string('é', 129), false), (string.Empty, false),
                     (" leading", false), ("trailing ", false), ("a\u0007b", false), ("a\u200Db", false), ("\uE000", false), ("a\u00A0b", false),
                     ("a\u2028b", false), ("a\u2029b", false),
                 })
        {
            cases.Add(new JsonObject { ["text"] = text, ["ok"] = ok });
        }

        return cases;
    }

    // --- cases and requests ---

    private void Case(string name, string description, string[] registrations, string[]? alertsOff = null, int? recordCap = null,
        int? criticalReserve = null, JsonNode[]? records = null)
    {
        _case = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["given"] = new JsonObject
            {
                ["registrations"] = new JsonArray([.. registrations.Select(r => (JsonNode)r)]),
                ["records"] = new JsonArray(records ?? []),
                ["heartbeatIds"] = new JsonArray(),
                ["recordCap"] = recordCap,
                ["criticalReserve"] = criticalReserve,
                ["alertsOff"] = new JsonArray([.. (alertsOff ?? []).Select(k => (JsonNode)k)]),
            },
            ["requests"] = new JsonArray(),
        };
        _cases.Add(_case);
    }

    private void Accept(string body, bool notified = false, bool known = false, string? link = null, DateTime? received = null)
    {
        var expect = Status("accepted");
        expect["parsed"] = JsonNode.Parse(body);
        expect["known"] = known;
        expect["notified"] = notified;
        expect["link"] = link;
        Send(body, expect, accepted: true, known: known, received: received);
    }

    private void Invalid(string body, string? schemaNamespace) => Invalid(Encoding.UTF8.GetBytes(body), schemaNamespace);

    private void Invalid(byte[] body, string? schemaNamespace) =>
        Send(body, Problem(400, "invalid-envelope"), parser: true, schemaNamespace: schemaNamespace);

    private void Send(
        string body, JsonObject expect, string? key = null, string? token = "rigging-token", string? header = null, string? signedWith = "from-key",
        string? contentType = null, string? encoding = null, DateTime? received = null, bool restart = false, bool accepted = false, bool known = false,
        bool noHeader = false, bool twice = false, bool parser = false, int repeat = 1) =>
        Send(Encoding.UTF8.GetBytes(body), expect, key, token, header, signedWith, contentType, encoding, received, restart, accepted, known,
            noHeader, twice, parser, null, repeat);

    private void Send(
        byte[] body, JsonObject expect, string? key = null, string? token = "rigging-token", string? header = null, string? signedWith = "from-key",
        string? contentType = null, string? encoding = null, DateTime? received = null, bool restart = false, bool accepted = false, bool known = false,
        bool noHeader = false, bool twice = false, bool parser = false, string? schemaNamespace = null, int repeat = 1)
    {
        key ??= "test-key-a";
        if (expect["json"]?["status"]?.GetValue<string>() == "accepted" && expect["parsed"] is null)
        {
            expect["parsed"] = JsonNode.Parse(body);
            expect["known"] = known;
            expect["notified"] = false;
            expect["link"] = null;
        }

        var headers = new JsonArray { new JsonArray("Content-Type", contentType ?? "application/cloudevents+json") };
        if (encoding is not null)
        {
            headers.Add(new JsonArray("Content-Encoding", encoding));
        }

        if (!noHeader)
        {
            var value = header ?? Header(key, "logbook/event/v1\n", body);
            headers.Add(new JsonArray("Logbook-Signature", value));
            if (twice)
            {
                headers.Add(new JsonArray("Logbook-Signature", value));
            }
        }

        var request = Request("POST", Events, token, headers, body, expect, received, restart);
        request["signedWith"] = header is null && !noHeader ? key : signedWith == "from-key" ? null : signedWith;
        request["parserCase"] = accepted || parser;
        request["schemaNamespace"] = schemaNamespace ?? (known ? "logbook" : null);
        if (repeat > 1)
        {
            request["repeat"] = repeat;
        }
    }

    private void Register(string token, string body, JsonObject expect) =>
        Request("POST", Sources, token, [new JsonArray("Content-Type", "application/json")], Encoding.UTF8.GetBytes(body), expect, null, false);

    private void Rotate(string body, JsonObject expect, string key = "test-key-a", string? header = null, string? signedWith = "from-key",
        string installId = InstallA, DateTime? received = null, string? token = "rigging-token", string contentType = "application/json")
    {
        var headers = new JsonArray
        {
            new JsonArray("Content-Type", contentType),
            new JsonArray("Logbook-Signature", header ?? Header(key, "logbook/key-rotation/v1\n", body)),
        };
        var request = Request("POST", $"{Sources}/{installId}/rotations", token, headers, Encoding.UTF8.GetBytes(body), expect, received, false);
        request["signedWith"] = header is null ? key : signedWith == "from-key" ? null : signedWith;
    }

    private void Get(string path, JsonObject expect, DateTime? received = null) => Request("GET", path, "rigging-token", [], [], expect, received, false);

    private void Delete(JsonObject expect) => Request("DELETE", Sources + "/me", "rigging-token", [], [], expect, null, false);

    private JsonObject Request(string method, string path, string? token, JsonArray headers, byte[] body, JsonObject expect, DateTime? received, bool restart)
    {
        var request = new JsonObject
        {
            ["received"] = Time(received ?? Received),
            ["restartBefore"] = restart,
            ["method"] = method,
            ["path"] = path,
            ["token"] = token,
            ["headers"] = headers,
            ["signedWith"] = null,
            ["parserCase"] = false,
            ["schemaNamespace"] = null,
            ["body"] = Convert.ToBase64String(body),
        };
        if (System.Text.Unicode.Utf8.IsValid(body))
        {
            request["bodyText"] = Encoding.UTF8.GetString(body);
        }

        request["expect"] = expect;
        _case["requests"]!.AsArray().Add(request);
        return request;
    }

    private static JsonObject Status(string status) => new() { ["status"] = 202, ["json"] = new JsonObject { ["status"] = status } };

    private static JsonObject Problem(int status, string? code)
    {
        var problem = new JsonObject { ["status"] = status };
        if (code is not null)
        {
            problem["code"] = code;
        }

        return problem;
    }

    private JsonObject Registered(int status, string source, string state, string key, int generation) => new()
    {
        ["status"] = status,
        ["json"] = new JsonObject { ["source"] = source, ["state"] = state, ["homeportId"] = HomeportId, ["keyId"] = KeyId(key), ["generation"] = generation },
    };

    private JsonObject StatusOf(string key, int generation, DateTime lastHeard) => new()
    {
        ["status"] = 200,
        ["json"] = new JsonObject
        {
            ["source"] = SourceA, ["state"] = "approved", ["homeportId"] = HomeportId, ["keyId"] = KeyId(key), ["generation"] = generation,
            ["lastHeard"] = Time(lastHeard),
        },
    };

    // --- bodies ---

    private string Body(string type, string severity, JsonObject data, string? subject = null, string? critical = null, bool delivered = false,
        DateTime? time = null, string? id = null, string? source = null)
    {
        var body = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = id ?? NextId(),
            ["source"] = source ?? SourceA,
            ["type"] = type,
        };
        if (subject is not null)
        {
            body["subject"] = subject;
        }

        body["time"] = Time(time ?? Happened);
        body["datacontenttype"] = "application/json";
        body["severity"] = severity;
        body["data"] = data.DeepClone();
        if (delivered)
        {
            body["delivered"] = "source";
        }

        if (critical is not null)
        {
            body["critical"] = critical;
        }

        return body.ToJsonString(Compact);
    }

    private string Heartbeat(DateTime time) => Body(LogbookEvent.HeartbeatType, "info", new JsonObject { ["queued"] = 0 }, time: time);

    private string Sized(int length)
    {
        var id = NextId();
        var empty = Body(Unknown, "info", new JsonObject { ["pad"] = string.Empty }, id: id);
        return Body(Unknown, "info", new JsonObject { ["pad"] = new string('x', length - Encoding.UTF8.GetByteCount(empty)) }, id: id);
    }

    private static JsonObject Nested(int levels)
    {
        var data = new JsonObject();
        for (var level = 1; level < levels; level++)
        {
            data = new JsonObject { ["a"] = data };
        }

        return data;
    }

    private string Registration(string source, string key, string name = "Rigging on nas") => new JsonObject
    {
        ["source"] = source,
        ["name"] = name,
        ["publicKey"] = Convert.ToBase64String(_keys[key].ExportSubjectPublicKeyInfo()),
        ["sourceUrl"] = "https://rigging.example.com",
    }.ToJsonString(Compact);

    private string RotationBody(string oldKey, string newKey, int generation, DateTime now) => new JsonObject
    {
        ["homeportId"] = HomeportId,
        ["source"] = SourceA,
        ["oldKeyId"] = KeyId(oldKey),
        ["newPublicKey"] = Convert.ToBase64String(_keys[newKey].ExportSubjectPublicKeyInfo()),
        ["generation"] = generation,
        ["expires"] = Time(now.AddMinutes(5)),
    }.ToJsonString(Compact);

    // The same ids every time it's written.
    private string NextId() => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("vector-" + (++_ids).ToString(CultureInfo.InvariantCulture))).AsSpan(0, 16));

    private static string Time(DateTime time) => time.ToString(LogbookEvent.TimeFormat, CultureInfo.InvariantCulture);

    // --- keys ---

    private void LoadKeys()
    {
        var existing = File.Exists(LogbookVectorFile.Path) ? JsonNode.Parse(File.ReadAllText(LogbookVectorFile.Path))!["keys"]!.AsArray() : [];
        foreach (var name in "abcdefg".Select(c => "test-key-" + c))
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            if (existing.FirstOrDefault(k => k!["name"]!.GetValue<string>() == name) is { } kept)
            {
                key.ImportPkcs8PrivateKey(Convert.FromBase64String(kept["pkcs8"]!.GetValue<string>()), out _);
            }

            _keys[name] = key;
        }
    }

    private string KeyId(string name) => LogbookKeys.KeyId(_keys[name].ExportSubjectPublicKeyInfo());

    private string Header(string key, string tag, string body) => Header(key, tag, Encoding.UTF8.GetBytes(body));

    private string Header(string key, string tag, byte[] body)
    {
        var signature = _keys[key].SignData([.. Encoding.ASCII.GetBytes(tag), .. body], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"keyid=\"{KeyId(key)}\", sig=\"{Base64Url.EncodeToString(signature)}\"";
    }

    // The last of 86 characters carries 2 bits; the next letter sets an unused one and decodes to the same bytes.
    private static string NonCanonical(string header) => header[..^2] + (char)(header[^2] + 1) + "\"";
}
