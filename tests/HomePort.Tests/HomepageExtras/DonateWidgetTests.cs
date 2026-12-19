using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Stripe;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Donate;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

public sealed partial class DonateWidgetTests : IDisposable
{
    private const string SecretKey = "sk_test_synthetic-donate-key";
    private const string Type = DonateWidget.TypeId;
    private const string CheckoutUrl = "https://checkout.stripe.com/c/pay/cs_test_synthetic";


    private readonly MonitorTestApp _app = new(DonateFeed.ClientName, TimeSpan.FromMinutes(2));
    private readonly List<string> _forms = [];
    private string? _donorTag;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public DonateWidgetTests()
    {
        _app.Upstream.Respond = request =>
        {
            if (request.Headers.Authorization?.ToString() != "Bearer " + SecretKey)
            {
                return FakeUpstream.Status(HttpStatusCode.Unauthorized);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
            {
                var form = Uri.UnescapeDataString(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                lock (_forms)
                {
                    _forms.Add(form);
                    // Stripe keeps the first donor's tag on their sessions; later tags (a new owner's) have none.
                    _donorTag ??= Reference().Match(form) is { Success: true } match ? match.Groups[1].Value : null;
                }

                return FakeUpstream.Json($$"""{"id": "cs_test_synthetic", "object": "checkout.session", "url": "{{CheckoutUrl}}"}""");
            }

            return request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/checkout/sessions"
                ? FakeUpstream.Json(Sessions(_donorTag ?? "homeport-none-none"))
                : FakeUpstream.Status(HttpStatusCode.NotFound);
        };
    }

    public void Dispose() => _app.Dispose();

    // Stripe's newest completed checkouts: two the donor made through HomePort, and others that must never show as theirs:
    // someone else's, theirs for another product, one claiming their reference without HomePort's metadata, the same
    // donor id from another HomePort install sharing the Stripe account, and one that only has their email address.
    private static string Sessions(string tag)
    {
        var otherInstall = "homeport-" + new string('0', 32) + tag[^33..];
        return $$"""
            {"object": "list", "has_more": false, "data": [
              {{Session("cs_own_1", 500, tag, tag, "prod_Synthetic1")}},
              {{Session("cs_other", 9900, "homeport-x-y", "homeport-x-y", "prod_Synthetic1")}},
              {{Session("cs_own_2", 1250, tag, tag, "prod_Synthetic1")}},
              {{Session("cs_other_product", 777, tag, tag, "prod_Elsewhere")}},
              {{Session("cs_forged", 333, tag, null, "prod_Synthetic1")}},
              {{Session("cs_other_install", 555, otherInstall, otherInstall, "prod_Synthetic1")}},
              {{Session("cs_email_only", 4242, null, null, null)}},
              {{Session("cs_unpaid", 6000, tag, tag, "prod_Synthetic1", "unpaid")}}
            ]}
            """;
    }

    [System.Text.RegularExpressions.GeneratedRegex("client_reference_id=([^&]+)")]
    private static partial System.Text.RegularExpressions.Regex Reference();

    private static string Session(string id, long amount, string? reference, string? donor, string? product, string paymentStatus = "paid")
    {
        var metadata = new Dictionary<string, string>();
        if (donor is not null)
        {
            metadata[StripeClient.DonorKey] = donor;
        }

        if (product is not null)
        {
            metadata[StripeClient.ProductKey] = product;
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["object"] = "checkout.session", ["amount_total"] = amount, ["currency"] = "usd", ["created"] = 1765000000, ["payment_status"] = paymentStatus,
            ["status"] = "complete", ["client_reference_id"] = reference, ["metadata"] = metadata,
            ["customer_details"] = new Dictionary<string, string> { ["email"] = "donor@example.test" },
        });
    }

    private async Task SetUpAsync(Action<DonateSettings>? change = null, string? secretKey = SecretKey, int groupId = GroupLevels.User)
    {
        var settings = new DonateSettings { ProductId = "prod_Synthetic1", Minimum = 300, ShowUserHistory = true };
        change?.Invoke(settings);
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(DonateSettings.Section, settings);
        if (secretKey is not null)
        {
            await _app.SetSecretAsync(DonateSettings.SecretKeySecret, secretKey);
        }
    }

    private async Task<HttpClient> DonorAsync()
    {
        var user = await _app.Factory.AddUserAsync(CompatCalls.Unique("donor"), GroupLevels.User);
        return await UserWithEmailAsync(user, "donor@example.test");
    }

    private async Task<HttpClient> UserWithEmailAsync(User user, string email)
    {
        await _app.Factory.UpdateAsync(async db =>
        {
            (await db.Users.FindAsync([user.Id], Cancel))!.Email = email;
            await db.SaveChangesAsync(Cancel);
        });
        return await _app.Factory.SignedInClientAsync(user);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CheckoutAsync(HttpClient client, object body, bool header = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(DonateWidget.CheckoutPath, UriKind.Relative))
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (header)
        {
            request.Headers.Add("X-HomePort-Homepage", "1");
        }

        using var response = await client.SendAsync(request, Cancel);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    [Fact]
    public async Task The_card_needs_the_key_and_product_and_shows_the_donors_own_history_without_any_key()
    {
        await SetUpAsync(secretKey: null);
        using var donor = await DonorAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MonitorTestApp.CardAsync(donor, Type)).Status);
        await _app.SetSecretAsync(DonateSettings.SecretKeySecret, SecretKey);
        await CheckoutAsync(donor, new { amount = "5.00" });

        var (status, body) = await MonitorTestApp.CardAsync(donor, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal(("3.00", "USD", "At least 3.00 USD"), (data.GetProperty("minimum").GetString(), data.GetProperty("currency").GetString(), data.GetProperty("minimumText").GetString()));
        Assert.Equal(["5.00 USD", "12.50 USD"], data.GetProperty("history").EnumerateArray().Select(d => d.GetProperty("amount").GetString()));
        Assert.Equal("?status=complete&limit=100", Assert.Single(_app.Upstream.Requests, r => r.Method == HttpMethod.Get).RequestUri!.Query);
        Assert.DoesNotContain(SecretKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("donor@example.test", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_donate_button_gets_a_stripe_checkout_for_the_amount_and_never_the_key()
    {
        await SetUpAsync();
        using var donor = await DonorAsync();

        var (status, body) = await CheckoutAsync(donor, new { amount = "7.50" });
        var (low, lowBody) = await CheckoutAsync(donor, new { amount = "2.99" });
        var (noHeader, _) = await CheckoutAsync(donor, new { amount = "7.50" }, header: false);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CheckoutUrl, body.GetProperty("url").GetString());
        Assert.DoesNotContain(SecretKey, body.GetRawText(), StringComparison.Ordinal);
        var form = Assert.Single(_forms);
        Assert.Contains("line_items[0][price_data][unit_amount]=750", form, StringComparison.Ordinal);
        Assert.Contains("line_items[0][price_data][product]=prod_Synthetic1", form, StringComparison.Ordinal);
        Assert.Contains("line_items[0][price_data][currency]=usd", form, StringComparison.Ordinal);
        Assert.Matches("client_reference_id=homeport-[0-9a-f]{32}-[0-9a-f]{32}&", form);
        Assert.EndsWith($"metadata[homeport_donor]={_donorTag}", form, StringComparison.Ordinal);
        Assert.Contains("metadata[homeport_product]=prod_Synthetic1", form, StringComparison.Ordinal);
        Assert.DoesNotContain("email", form, StringComparison.Ordinal);
        Assert.Contains("success_url=http://localhost/api/v2/homepage/donate/success", form, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, low);
        Assert.Equal("That amount isn't allowed. Check the minimum.", lowBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, noHeader);
        _app.AssertNotLogged(SecretKey);
    }

    [Fact]
    public async Task The_compat_routes_create_checkouts_and_list_history_behind_the_gate()
    {
        await SetUpAsync(groupId: GroupLevels.PowerUser);
        using var donor = await DonorAsync();
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate/500")).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        Assert.Empty(_app.Upstream.Requests);
        await _app.Factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Single(i => i.Type == Type).RequiredGroupId = GroupLevels.Guest;
            await db.SaveChangesAsync(Cancel);
        });

        var fromPath = await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate/500");
        var fromBody = await CompatCalls.PostAsync(guest, "/api/v2/homepage/donate", new { amount = "1000" });
        var tooLow = await CompatCalls.PostAsync(guest, "/api/v2/homepage/donate", new { amount = "5" });
        var history = await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate");
        var guestHistory = await CompatCalls.GetAsync(guest, "/api/v2/homepage/donate");

        fromPath.AssertSuccess(null);
        Assert.Equal(("cs_test_synthetic", CheckoutUrl), (fromPath.Data.GetProperty("id").GetString(), fromPath.Data.GetProperty("url").GetString()));
        fromBody.AssertSuccess(null);
        tooLow.AssertError(HttpStatusCode.UnprocessableEntity, DonateCompat.AmountError);
        Assert.Equal([500L, 1250L], history.Data.EnumerateArray().Select(d => d.GetProperty("amount").GetInt64()));
        Assert.Empty(guestHistory.Data.EnumerateArray());
        // A guest has no user id, so their checkout carries no donor and no history can ever find it.
        Assert.DoesNotContain("client_reference_id", _forms[1], StringComparison.Ordinal);
        Assert.DoesNotContain("homeport_donor", _forms[1], StringComparison.Ordinal);

        // "donate/" without an amount is Organizr's checkout for the minimum (300), not the history.
        var checkouts = _forms.Count;
        var noAmount = await CompatCalls.GetAsync(guest, "/api/v2/homepage/donate/");
        noAmount.AssertSuccess(null);
        Assert.Equal("cs_test_synthetic", noAmount.Data.GetProperty("id").GetString());
        Assert.Equal(checkouts + 1, _forms.Count);
        Assert.Contains("line_items[0][price_data][unit_amount]=300&", _forms[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Taking_a_donors_email_address_shows_none_of_their_donations()
    {
        await SetUpAsync();
        using var donor = await DonorAsync();
        await CheckoutAsync(donor, new { amount = "5.00" });
        var attacker = await _app.Factory.AddUserAsync(CompatCalls.Unique("taker"), GroupLevels.User);
        using var taker = await UserWithEmailAsync(attacker, "donor@example.test");

        var (status, body) = await MonitorTestApp.CardAsync(taker, Type);
        var compat = await CompatCalls.GetAsync(taker, "/api/v2/homepage/donate");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(JsonElement.Parse(body).GetProperty("history").EnumerateArray());
        Assert.True(JsonElement.Parse(body).GetProperty("historyEmpty").GetBoolean());
        Assert.Empty(compat.Data.EnumerateArray());
        // The donor still sees exactly their own, for this product: never someone else's, another product's, an untagged
        // session, one whose reference wasn't set by HomePort, one from another install, or one complete but never paid.
        var own = await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate");
        Assert.Equal(["cs_own_1", "cs_own_2"], own.Data.EnumerateArray().Select(d => d.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_row_given_to_someone_new_gets_a_new_donor_id_and_none_of_the_old_owners_donations()
    {
        await SetUpAsync();
        var user = await _app.Factory.AddUserAsync(CompatCalls.Unique("owner"), GroupLevels.User);
        using var client = await _app.Factory.SignedInClientAsync(user);
        await CheckoutAsync(client, new { amount = "5.00" });
        Assert.Equal(["cs_own_1", "cs_own_2"], (await CompatCalls.GetAsync(client, "/api/v2/homepage/donate")).Data.EnumerateArray().Select(d => d.GetProperty("id").GetString()));

        // What the importer does when it gives the row to someone else (OrganizrImport.People).
        await _app.Factory.UpdateAsync(async db =>
        {
            (await db.Users.FindAsync([user.Id], Cancel))!.DonorId = null;
            await db.SaveChangesAsync(Cancel);
        });
        var gets = _app.Upstream.Requests.Count(r => r.Method == HttpMethod.Get);

        Assert.Empty((await CompatCalls.GetAsync(client, "/api/v2/homepage/donate")).Data.EnumerateArray());
        Assert.Equal(gets, _app.Upstream.Requests.Count(r => r.Method == HttpMethod.Get));
        await CheckoutAsync(client, new { amount = "5.00" });
        Assert.Matches("client_reference_id=homeport-[0-9a-f]{32}-[0-9a-f]{32}&", _forms[^1]);
        Assert.DoesNotContain(_donorTag!, _forms[^1], StringComparison.Ordinal);
        Assert.Empty((await CompatCalls.GetAsync(client, "/api/v2/homepage/donate")).Data.EnumerateArray());
    }

    [Fact]
    public void Amounts_follow_stripes_decimals_and_ugx_has_two()
    {
        Assert.Equal("5.00 UGX", DonateFeed.Format(500, "ugx"));
        Assert.Equal("500 JPY", DonateFeed.Format(500, "jpy"));
        Assert.Equal(2, DonateFeed.Decimals("UGX"));
        Assert.False(DonateFeed.IsPaid(new StripeDonation("cs", 1, "usd", DateTimeOffset.UnixEpoch, "unpaid", null, null)));
        Assert.True(DonateFeed.IsPaid(new StripeDonation("cs", 1, "usd", DateTimeOffset.UnixEpoch, "no_payment_required", null, null)));
    }

    [Fact]
    public async Task Whole_unit_currencies_never_ask_for_or_charge_a_fraction()
    {
        await SetUpAsync(s => { s.Currency = "ugx"; s.Minimum = 100; });
        using var donor = await DonorAsync();

        var card = JsonElement.Parse((await MonitorTestApp.CardAsync(donor, Type)).Body);
        var (fraction, fractionBody) = await CheckoutAsync(donor, new { amount = "1.5" });
        var (whole, _) = await CheckoutAsync(donor, new { amount = "2" });

        Assert.Equal(("1", "1.00"), (card.GetProperty("step").GetString(), card.GetProperty("minimum").GetString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fraction);
        Assert.Equal("Donate a whole amount: this currency has no fractions.", fractionBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, whole);
        Assert.Contains("line_items[0][price_data][unit_amount]=200&", Assert.Single(_forms), StringComparison.Ordinal);

        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        Assert.StartsWith("Stripe only charges whole ISK", (await DonateAdmin.SaveAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>(),
            services.GetRequiredService<SecretStore>(), TimeProvider.System, admin, new DonateSettings { ProductId = "prod_Synthetic1", Currency = "isk", Minimum = 150 },
            null, null, Cancel))?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Amounts_are_read_exactly_as_typed_and_never_rounded()
    {
        await SetUpAsync(s => { s.Currency = "jpy"; s.Minimum = 100; });
        using var donor = await DonorAsync();

        var (half, halfBody) = await CheckoutAsync(donor, new { amount = "300.5" });
        var (whole, _) = await CheckoutAsync(donor, new { amount = "300" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, half);
        Assert.Equal("Donate a whole amount: this currency has no fractions.", halfBody.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, whole);
        Assert.Contains("line_items[0][price_data][unit_amount]=300&", Assert.Single(_forms), StringComparison.Ordinal);
        Assert.Equal((750L, (string?)null), DonateFeed.ParseAmount("7,50", "usd"));
        Assert.Equal((700L, (string?)null), DonateFeed.ParseAmount("7.000", "usd"));
        Assert.Equal("Use at most 2 decimal places.", DonateFeed.ParseAmount("7.505", "usd").Error);
        Assert.Equal("Donate a whole amount: this currency has no fractions.", DonateFeed.ParseAmount("5.5", "ugx").Error);
        Assert.Equal((500L, (string?)null), DonateFeed.ParseAmount("5", "ugx"));
        Assert.NotNull(DonateFeed.ParseAmount("1e3", "usd").Error);
        Assert.NotNull(DonateFeed.ParseAmount("-5", "usd").Error);

        // The card sends what was typed and checks it against the input's step itself; it never rounds.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "HomePort.slnx")))
        {
            root = root.Parent!;
        }

        var script = await File.ReadAllTextAsync(Path.Combine(root.FullName, "src", "HomePort.Web", "wwwroot", "js", "widgets", "donate.js"), Cancel);
        Assert.DoesNotContain("Math.round", script, StringComparison.Ordinal);
        Assert.Contains("amount: text", script, StringComparison.Ordinal);
        Assert.Contains("input?.step", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_numeric_amount_from_an_old_page_is_refused_not_read_as_units()
    {
        await SetUpAsync();
        using var donor = await DonorAsync();

        // The card before amounts were sent as typed sent cents: 750 meant 7.50, and must never become 750.00.
        var (status, body) = await CheckoutAsync(donor, new { amount = 750 });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(DonateWidget.OldPageMessage, body.GetProperty("error").GetString());
        Assert.Empty(_forms);
        // The Organizr-compatible routes still take cents.
        (await CompatCalls.PostAsync(donor, "/api/v2/homepage/donate", new { amount = 750 })).AssertSuccess(null);
        Assert.Contains("line_items[0][price_data][unit_amount]=750&", Assert.Single(_forms), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unsupported_currency_is_reported_before_any_history_lookup()
    {
        await SetUpAsync();
        using var donor = await DonorAsync();
        await CheckoutAsync(donor, new { amount = "5.00" });
        await _app.SaveAsync(DonateSettings.Section, new DonateSettings { ProductId = "prod_Synthetic1", Minimum = 1000, ShowUserHistory = true, Currency = "kwd" });
        // A refused key would otherwise hide the currency behind a credentials failure.
        await _app.SetSecretAsync(DonateSettings.SecretKeySecret, "sk_test_wrong-synthetic");

        var card = JsonElement.Parse((await MonitorTestApp.CardAsync(donor, Type)).Body);

        Assert.Equal("settings", card.GetProperty("failure").GetString());
        Assert.DoesNotContain(_app.Upstream.Requests, request => request.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task Three_decimal_currencies_are_refused_when_saving_and_at_checkout()
    {
        await SetUpAsync(s => s.Currency = "kwd");
        using var donor = await DonorAsync();

        var card = JsonElement.Parse((await MonitorTestApp.CardAsync(donor, Type)).Body);
        var (status, _) = await CheckoutAsync(donor, new { amount = "5.00" });
        var compat = await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate/500");

        Assert.Equal("settings", card.GetProperty("failure").GetString());
        Assert.Equal(HttpStatusCode.Conflict, status);
        compat.AssertError(HttpStatusCode.Conflict, DonateFeed.UnsupportedCurrency);
        Assert.Empty(_forms);

        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        foreach (var currency in new[] { "bhd", "JOD", "kwd", "omr", "tnd" })
        {
            Assert.Equal(DonateFeed.UnsupportedCurrency, (await DonateAdmin.SaveAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SettingsStore>(),
                services.GetRequiredService<SecretStore>(), TimeProvider.System, admin, new DonateSettings { ProductId = "prod_Synthetic1", Currency = currency, Minimum = 1000 },
                null, null, Cancel))?.Message);
        }
    }

    [Fact]
    public async Task A_refused_key_is_a_credentials_failure_and_409_in_compat()
    {
        await SetUpAsync(secretKey: "sk_test_wrong-synthetic");
        using var donor = await DonorAsync();
        // A refused checkout still gives the donor their id, so the card asks Stripe for their history.
        Assert.Equal(HttpStatusCode.BadGateway, (await CheckoutAsync(donor, new { amount = "5.00" })).Status);

        var (status, body) = await MonitorTestApp.CardAsync(donor, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("credentials", JsonElement.Parse(body).GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(donor, "/api/v2/homepage/donate/500")).AssertError(HttpStatusCode.Conflict, DonateCompat.ConnectionError);
    }

    [Fact]
    public async Task The_return_pages_are_plain_html_that_reads_nothing_from_the_link()
    {
        using var guest = _app.Factory.AnonymousClient();

        using var success = await guest.GetAsync(new Uri("/api/v2/homepage/donate/success?message=<script>x</script>", UriKind.Relative), Cancel);
        using var cancel = await guest.GetAsync(new Uri("/api/v2/homepage/donate/cancel", UriKind.Relative), Cancel);
        var html = await success.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal("text/html", success.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Thank you!", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>x", html, StringComparison.Ordinal);
        Assert.Contains("Donation cancelled", await cancel.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_admins_change_stripe_settings_and_keys_stay_write_only()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Null(await DonateAdmin.SaveAsync(db, store, secrets, TimeProvider.System, coAdmin,
            new DonateSettings { ProductId = "prod_Evil", Minimum = 1, Currency = "eur", Heading = "Chip in" }, "sk_test_co-admin", null, Cancel));
        var saved = await store.GetAsync<DonateSettings>(DonateSettings.Section, Cancel);
        Assert.Equal(("prod_Synthetic1", 300, "usd", "Chip in"), (saved.ProductId, saved.Minimum, saved.Currency, saved.Heading));
        Assert.Equal(SecretKey, await secrets.GetAsync(DonateSettings.SecretKeySecret, Cancel));

        Assert.NotNull(await DonateAdmin.SaveAsync(db, store, secrets, TimeProvider.System, admin, saved, "pk_test_publishable", null, Cancel));
        Assert.NotNull(await DonateAdmin.SaveAsync(db, store, secrets, TimeProvider.System, admin, new DonateSettings { Currency = "dollars" }, null, null, Cancel));
        Assert.Null(await DonateAdmin.SaveAsync(db, store, secrets, TimeProvider.System, admin, saved, SecretStore.Masked, "pk_test_synthetic", Cancel));
        Assert.Equal(SecretKey, await secrets.GetAsync(DonateSettings.SecretKeySecret, Cancel));
        Assert.Equal(["Donate settings", "Donate settings and Stripe keys"], (await _app.Factory.AuditAsync("homepage.update")).Select(e => e.Detail));
    }
}
