using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomePort.Integrations.Stripe;

/// <summary>A Checkout Session Stripe created: its id and the hosted payment page to send the donor to.</summary>
public sealed record StripeCheckout(string Id, string Url);

/// <summary>
/// A completed checkout: amount in the smallest currency unit, the currency, when it was made, and the tags HomePort put on
/// it when it created it (<see cref="StripeClient.CreateCheckoutAsync"/>): the donor and the product, null on others.
/// </summary>
public sealed record StripeDonation(string Id, long Amount, string Currency, DateTimeOffset Created, string PaymentStatus, string? Donor, string? Product);

/// <summary>What Stripe answered: the status, and the value when it was a readable 2xx answer.</summary>
public sealed record StripeAnswer<T>(HttpStatusCode Status, T? Value)
    where T : class;

/// <summary>
/// Stripe's REST API, from its public documentation (docs.stripe.com/api): <c>POST v1/checkout/sessions</c> creates a
/// hosted payment page (<c>mode=payment</c>, one line item priced inline against the configured product), tagged with the
/// donor (<c>client_reference_id</c> and <c>metadata[homeport_donor]</c>) and the product (<c>metadata[homeport_product]</c>);
/// <c>GET v1/checkout/sessions?status=complete&amp;limit=100</c> lists the newest completed ones, whose tags the caller
/// filters by (Stripe can't filter Checkout Sessions by metadata). The secret key goes in the <c>Authorization</c> header
/// and never leaves the server.
/// </summary>
public sealed class StripeClient(HttpClient http)
{
    public const string ApiUrl = "https://api.stripe.com/";

    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>How many of the newest completed checkouts a history looks through: Stripe's largest page.</summary>
    public const int RecentWindow = 100;

    public const string DonorKey = "homeport_donor";

    public const string ProductKey = "homeport_product";

    public static IntegrationServer Server { get; } = IntegrationServer.Create(ApiUrl)!;

    /// <summary>
    /// A checkout for <paramref name="amount"/> (smallest currency unit). Throws <see cref="HttpRequestException"/> when
    /// Stripe can't be reached and <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<StripeAnswer<StripeCheckout>> CreateCheckoutAsync(
        string secretKey, string productId, long amount, string currency, Uri successUrl, Uri cancelUrl, string? donor, CancellationToken cancellationToken)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("submit_type", "donate"),
            new("line_items[0][quantity]", "1"),
            new("line_items[0][price_data][currency]", currency),
            new("line_items[0][price_data][product]", productId),
            new("line_items[0][price_data][unit_amount]", amount.ToString(CultureInfo.InvariantCulture)),
            new("success_url", successUrl.AbsoluteUri),
            new("cancel_url", cancelUrl.AbsoluteUri),
            new($"metadata[{ProductKey}]", productId),
        };
        if (!string.IsNullOrEmpty(donor))
        {
            fields.Add(new("client_reference_id", donor));
            fields.Add(new($"metadata[{DonorKey}]", donor));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/checkout/sessions") { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new(answer.Status, answer.Body is null ? null : ParseCheckout(answer.Body));
    }

    /// <summary>The <see cref="RecentWindow"/> newest completed checkouts, all of them. Throws like <see cref="CreateCheckoutAsync"/>.</summary>
    public async Task<StripeAnswer<IReadOnlyList<StripeDonation>>> ListRecentAsync(string secretKey, CancellationToken cancellationToken)
    {
        var query = $"v1/checkout/sessions?status=complete&limit={RecentWindow}";
        using var request = new HttpRequestMessage(HttpMethod.Get, query);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new(answer.Status, answer.Body is null ? null : ParseDonations(answer.Body));
    }

    internal static StripeCheckout? ParseCheckout(byte[] body) => Read(body, root =>
        Text(root, "id") is { } id && Text(root, "url") is { } url &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? new StripeCheckout(id, uri.AbsoluteUri)
            : null);

    internal static IReadOnlyList<StripeDonation>? ParseDonations(byte[] body) => Read<IReadOnlyList<StripeDonation>>(body, root =>
        root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? [.. data.EnumerateArray()
                .Where(session => session.ValueKind == JsonValueKind.Object)
                .Take(RecentWindow)
                .Select(session => (Session: session, Id: Text(session, "id"), Amount: Long(session, "amount_total"), Created: Long(session, "created")))
                .Where(found => found.Id is not null && found.Amount is >= 0 && found.Created is > 0 and < 253402300800)
                .Select(found => new StripeDonation(found.Id!, found.Amount!.Value, Text(found.Session, "currency") ?? string.Empty,
                    DateTimeOffset.FromUnixTimeSeconds(found.Created!.Value), Text(found.Session, "payment_status") ?? string.Empty,
                    Text(found.Session, "client_reference_id") is { } reference && Metadata(found.Session, DonorKey) == reference ? reference : null,
                    Metadata(found.Session, ProductKey)))]
            : null);

    private static T? Read<T>(byte[] body, Func<JsonElement, T?> read)
        where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name)
    {
        var text = element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return string.IsNullOrEmpty(text) || text.Length > 2000 ? null : text;
    }

    private static string? Metadata(JsonElement session, string key) =>
        session.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object ? Text(metadata, key) : null;

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
