using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Logbook;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Logbook;

/// <summary>Logbook pairing (docs/logbook-events.md §5): the token, the registration and the Admin's approval.</summary>
public sealed class LogbookPairingTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public LogbookPairingTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private const string Sources = "/api/admin/v1/logbook/sources";

    [Fact]
    public async Task Only_a_rigging_or_ship_service_token_on_its_own_gets_logbook_write()
    {
        var owner = await _factory.AddUserAsync("josh-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);

        Assert.Equal("token.invalid-ownerscope", (await CreateAsync(owner, "external", AgentScopes.LogbookWrite)).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateAsync(owner, "rigging", AgentScopes.LogbookWrite, AgentScopes.Read)).Error?.Code);
        Assert.Equal("token.invalid-scopes", (await CreateKindAsync(owner, "rigging", ApiToken.KindAgent, AgentScopes.LogbookWrite)).Error?.Code);
        Assert.Null((await CreateAsync(owner, "ship", AgentScopes.LogbookWrite)).Error);
    }

    [Fact]
    public async Task A_source_registers_waits_and_is_approved_by_a_person()
    {
        var (owner, token, tokenId) = await TokenAsync("rigging");
        var (source, key) = NewSource("rigging");
        var installId = source[(source.IndexOf("//", StringComparison.Ordinal) + 2)..];
        using var client = _factory.CreateClient();

        Assert.Equal("source-unregistered", await CodeAsync(client, HttpMethod.Get, $"{Sources}/{installId}", token));

        using var created = await SendAsync(client, HttpMethod.Post, Sources, token, Registration(source, key));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var answer = await JsonAsync(created);
        Assert.Equal(("pending", 0), (answer.GetProperty("state").GetString(), answer.GetProperty("generation").GetInt32()));
        Assert.Equal(LogbookKeys.KeyId(key), answer.GetProperty("keyId").GetString());

        using var again = await SendAsync(client, HttpMethod.Post, Sources, token, Registration(source, key, name: "Another name"));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("already-registered", await CodeAsync(client, HttpMethod.Post, Sources, token, Registration(source, NewKey())));

        var (_, other, _) = await TokenAsync("rigging");
        Assert.Equal("source-taken", await CodeAsync(client, HttpMethod.Post, Sources, other, Registration(source, NewKey())));
        Assert.Equal("key-reused", await CodeAsync(client, HttpMethod.Post, Sources, other, Registration(NewSource("rigging").Source, key)));
        Assert.Equal("source-mismatch", await CodeAsync(client, HttpMethod.Post, Sources, other, Registration(NewSource("ship").Source, NewKey())));

        var id = await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.TokenId == tokenId).Select(s => s.Id).SingleAsync(Cancel));
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var page = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null));
            var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            await settings.SaveAsync(SecurityAlertSettings.Section, new SecurityAlertSettings(), Cancel);
            Assert.Equal(409, (await LogbookSources.ApproveAsync(page, id, Cancel))?.Status);

            var alerts = new SecurityAlertSettings();
            alerts.Email.Enabled = true;
            await settings.SaveAsync(SecurityAlertSettings.Section, alerts, Cancel);
            // On but with no mail server it reaches nobody, so it doesn't count.
            Assert.Equal(409, (await LogbookSources.ApproveAsync(page, id, Cancel))?.Status);
            alerts.Ntfy.Enabled = true;
            await settings.SaveAsync(SecurityAlertSettings.Section, alerts, Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SecurityAlertSettings.NtfyTopicName, "homeport-test", Cancel);
            var asToken = AdminCall.ForCommandLine(scope.ServiceProvider);
            Assert.Equal(403, (await LogbookSources.ApproveAsync(asToken, id, Cancel))?.Status);
            Assert.Null(await LogbookSources.ApproveAsync(page, id, Cancel));
        }

        using var status = await SendAsync(client, HttpMethod.Get, $"{Sources}/{installId}", token);
        var read = await JsonAsync(status);
        Assert.Equal("approved", read.GetProperty("state").GetString());
        Assert.False(read.TryGetProperty("lastHeard", out _));
        Assert.Matches("^[0-9a-f]{32}$", read.GetProperty("homeportId").GetString()!);
        Assert.Equal("not-found", await CodeAsync(client, HttpMethod.Get, $"{Sources}/{new string('0', 32)}", token));

        using var revoked = await SendAsync(client, HttpMethod.Delete, $"{Sources}/me", token);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal("auth.token-refused", await CodeAsync(client, HttpMethod.Get, $"{Sources}/{installId}", token));
        // The token ended the registration, so a new one may take the source (with a new key).
        using var repaired = await SendAsync(client, HttpMethod.Post, Sources, other, Registration(source, NewKey()));
        Assert.Equal(HttpStatusCode.Created, repaired.StatusCode);
    }

    [Fact]
    public async Task Only_a_logbook_token_gets_in_and_only_with_json()
    {
        var (_, token, _) = await TokenAsync("rigging");
        var owner = await _factory.AddUserAsync("josh-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var reader = (await CreateAsync(owner, "rigging", AgentScopes.Read)).Created!.Token;
        using var client = _factory.CreateClient();
        var body = Registration(NewSource("rigging").Source, NewKey());

        Assert.Equal("auth.required", await CodeAsync(client, HttpMethod.Post, Sources, null, body));
        Assert.Equal("auth.scope", await CodeAsync(client, HttpMethod.Post, Sources, reader, body));
        Assert.Equal("auth.scope", await CodeAsync(client, HttpMethod.Get, "/api/admin/v1/overview", token));
        Assert.Equal("auth.scope", await CodeAsync(client, HttpMethod.Post, "/mcp", token, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        Assert.Equal("request.media-type", await CodeAsync(client, HttpMethod.Post, Sources, token, body, "application/json; charset=utf-16"));
        Assert.Equal("request.too-large", await CodeAsync(client, HttpMethod.Post, Sources, token, new string(' ', LogbookEndpoints.BodyLimit) + body));
        Assert.Equal("invalid-envelope", await CodeAsync(client, HttpMethod.Post, Sources, token, body.Replace("\"name\"", "\"extra\":1,\"name\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_token_bucket_takes_a_burst_then_says_how_long_to_wait()
    {
        using var limits = new LogbookLimits();

        Assert.All(Enumerable.Range(0, LogbookLimits.Burst), _ => Assert.Null(limits.Take("token:1")));
        Assert.True(limits.Take("token:1") >= 1);
        Assert.Null(limits.Take("token:2"));
    }

    [Fact]
    public async Task The_source_pages_show_the_words_only_at_the_top_level()
    {
        var (owner, token, tokenId) = await TokenAsync("rigging");
        var (source, key) = NewSource("rigging");
        using var client = _factory.CreateClient();
        using var created = await SendAsync(client, HttpMethod.Post, Sources, token, Registration(source, key));
        var id = await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.TokenId == tokenId).Select(s => s.Id).SingleAsync(Cancel));
        using var admin = await _factory.SignedInClientAsync(owner);

        using var page = await admin.GetAsync(new Uri($"/admin/logbook/sources/{id}", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("frame-ancestors 'none'", string.Join(';', page.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        // The only way there from the menu.
        Assert.Contains("href=\"/admin/logbook/sources\"", await admin.GetStringAsync(new Uri("/admin/api-tokens", UriKind.Relative), Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Rigging on nas", "Rigging on nas")]
    [InlineData("nas\u00a0\u00a0admin", "(hidden: unusual characters)")]
    [InlineData(" nas", "(hidden: unusual characters)")]
    [InlineData("hp_abcdefghij0123456789ABCDEFGHIJKLMNOPQ4567", "(hidden: looks like a credential)")]
    public void Names_that_break_the_rules_are_hidden(string name, string shown) =>
        Assert.Equal(shown, LogbookSourcePage.Shown(new LogbookSource
        {
            Source = "rigging://" + new string('a', 32), Kind = "rigging", Name = name, SourceUrl = "https://nas",
            RegisteredKey = [], CurrentKey = [],
        }));

    [Theory]
    [InlineData("""{"a":1,"data":{"b":[0,"x",true]}}""", true)]
    [InlineData("""{"a":1,"a":2}""", false)]
    [InlineData("""{"data":{"b":1,"b":2}}""", false)]
    [InlineData("""{"\u0061":1}""", false)]
    [InlineData("""{"a b":1}""", false)]
    [InlineData("""{"a":null}""", false)]
    [InlineData("""{"a":1.0}""", false)]
    [InlineData("""{"a":1e2}""", false)]
    [InlineData("""{"a":-0}""", false)]
    [InlineData("""{"a":2147483648}""", false)]
    [InlineData("""{"a":"\ud800"}""", false)]
    [InlineData("""{"a":1} {}""", false)]
    [InlineData("""[1]""", false)]
    [InlineData("""{"data":{"a":{"a":{"a":{"a":{"a":{"a":{"a":1}}}}}}}}""", true)]
    [InlineData("""{"data":{"a":{"a":{"a":{"a":{"a":{"a":{"a":{"a":{"a":1}}}}}}}}}}""", false)]
    public void The_parser_is_strict(string json, bool accepted)
    {
        using var document = LogbookJson.Read(Encoding.UTF8.GetBytes(json));
        Assert.Equal(accepted, document is not null);
    }

    [Theory]
    [InlineData("https://rigging.example.com", true)]
    [InlineData("https://nas:8443", true)]
    [InlineData("https://192.168.1.20", true)]
    [InlineData("http://rigging.example.com", false)]
    [InlineData("https://rigging.example.com/", false)]
    [InlineData("https://Rigging.example.com", false)]
    [InlineData("https://rigging.example.com.", false)]
    [InlineData("https://rigging.example.com:443", false)]
    [InlineData("https://rigging.example.com:065", false)]
    [InlineData("https://user@rigging.example.com", false)]
    [InlineData("https://192.168.01.20", false)]
    [InlineData("https://1.2.3", false)]
    public void Source_addresses_must_be_canonical(string url, bool accepted) =>
        Assert.Equal(accepted, LogbookSources.IsCanonicalUrl(url));

    [Fact]
    public void The_pairing_words_come_from_the_shared_list()
    {
        var words = LogbookKeys.PairingWords(new string('a', 32), "rigging://" + new string('b', 32), "https://rigging.example.com", NewKey()).Split(' ');

        Assert.Equal(6, words.Length);
        Assert.All(words, word => Assert.Matches("^[a-z]+$", word));
    }

    private Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> CreateAsync(User owner, string owns, params string[] scopes) =>
        CreateKindAsync(owner, owns, ApiToken.KindService, scopes);

    private async Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> CreateKindAsync(User owner, string owns, string kind, params string[] scopes)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var call = AdminCall.ForPage(scope.ServiceProvider, new CurrentUser(owner.Id, owner.Username, GroupLevels.Admin, null));
        return await ApiTokensAdmin.CreateAsync(call,
            new ApiTokensAdmin.TokenRequest(null, 30, scopes) { Kind = kind, AgentName = "Sender on nas", OwnerScope = owns }, Cancel);
    }

    private async Task<(User Owner, string Token, int Id)> TokenAsync(string owns)
    {
        var owner = await _factory.AddUserAsync("josh-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var (created, error) = await CreateAsync(owner, owns, AgentScopes.LogbookWrite);
        Assert.Null(error);
        return (owner, created!.Token, created.Id);
    }

    private static (string Source, byte[] Key) NewSource(string kind) =>
        ($"{kind}://{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}", NewKey());

    private static byte[] NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportSubjectPublicKeyInfo();
    }

    private static string Registration(string source, byte[] key, string name = "Rigging on nas") => JsonSerializer.Serialize(
        new { source, name, publicKey = Convert.ToBase64String(key), sourceUrl = "https://rigging.example.com" });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? token, string? body = null, string mediaType = "application/json")
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", mediaType);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<string?> CodeAsync(HttpClient client, HttpMethod method, string path, string? token, string? body = null, string mediaType = "application/json")
    {
        using var response = await SendAsync(client, method, path, token, body, mediaType);
        return (await JsonAsync(response)).GetProperty("code").GetString();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
}
