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

public sealed class DonateWidgetTests : IDisposable
{
    private const string SecretKey = "sk_test_synthetic-donate-key";
    private const string Type = DonateWidget.TypeId;
    private const string CheckoutUrl = "https://checkout.stripe.com/c/pay/cs_test_synthetic";

    private const string Sessions = """
        {"object": "list", "has_more": false, "data": [
          {"id": "cs_test_1", "object": "checkout.session", "amount_total": 500, "currency": "usd", "created": 1765000000, "payment_status": "paid", "status": "complete"},
          {"id": "cs_test_2", "object": "checkout.session", "amount_total": 1250, "currency": "usd", "created": 1765100000, "payment_status": "paid", "status": "complete"}
        ]}
        """;

    private readonly MonitorTestApp _app = new(DonateFeed.ClientName, TimeSpan.FromMinutes(2));
    private readonly List<string> _forms = [];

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
                lock (_forms)
                {
                    _forms.Add(Uri.UnescapeDataString(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
                }

                return FakeUpstream.Json($$"""{"id": "cs_test_synthetic", "object": "checkout.session", "url": "{{CheckoutUrl}}"}""");
            }

            return request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/checkout/sessions"
                ? FakeUpstream.Json(Sessions)
                : FakeUpstream.Status(HttpStatusCode.NotFound);
        };
    }

    public void Dispose() => _app.Dispose();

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
        await _app.Factory.UpdateAsync(async db =>
        {
            (await db.Users.FindAsync([user.Id], Cancel))!.Email = "donor@example.test";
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

        var (status, body) = await MonitorTestApp.CardAsync(donor, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal(("3.00", "USD", "At least 3.00 USD"), (data.GetProperty("minimum").GetString(), data.GetProperty("currency").GetString(), data.GetProperty("minimumText").GetString()));
        Assert.Equal(["5.00 USD", "12.50 USD"], data.GetProperty("history").EnumerateArray().Select(d => d.GetProperty("amount").GetString()));
        Assert.Contains("customer_details[email]=donor@example.test", Uri.UnescapeDataString(Assert.Single(_app.Upstream.Requests).RequestUri!.Query), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("donor@example.test", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_donate_button_gets_a_stripe_checkout_for_the_amount_and_never_the_key()
    {
        await SetUpAsync();
        using var donor = await DonorAsync();

        var (status, body) = await CheckoutAsync(donor, new { amount = 750 });
        var (low, lowBody) = await CheckoutAsync(donor, new { amount = 299 });
        var (noHeader, _) = await CheckoutAsync(donor, new { amount = 750 }, header: false);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(CheckoutUrl, body.GetProperty("url").GetString());
        Assert.DoesNotContain(SecretKey, body.GetRawText(), StringComparison.Ordinal);
        var form = Assert.Single(_forms);
        Assert.Contains("line_items[0][price_data][unit_amount]=750", form, StringComparison.Ordinal);
        Assert.Contains("line_items[0][price_data][product]=prod_Synthetic1", form, StringComparison.Ordinal);
        Assert.Contains("line_items[0][price_data][currency]=usd", form, StringComparison.Ordinal);
        Assert.Contains("customer_email=donor@example.test", form, StringComparison.Ordinal);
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
        // A guest has no email, so their checkout doesn't name one.
        Assert.DoesNotContain("customer_email", _forms[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_key_is_a_credentials_failure_and_409_in_compat()
    {
        await SetUpAsync(secretKey: "sk_test_wrong-synthetic");
        using var donor = await DonorAsync();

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
