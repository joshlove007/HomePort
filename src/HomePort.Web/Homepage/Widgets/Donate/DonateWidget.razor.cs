using System.Globalization;
using System.Text.Json;
using HomePort.Integrations;
using HomePort.Integrations.Stripe;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>
/// The Donate card (docs/spec/homepage.md, item 40): a donation through Stripe's hosted checkout, and for signed-in
/// people, the donations they made while signed in (matched by their user id, never their email). Stripe's secret key never leaves the server; the card
/// only ever gets the checkout page's address.
/// </summary>
public sealed partial class DonateWidget
{
    public const string TypeId = "donate";

    public const string CheckoutPath = "/homepage/donate/checkout";

    public const string OldPageMessage = "This page is out of date. Reload it, then donate again.";

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        var (settings, _) = await DonateFeed.ReadSavedAsync(context);
        var currency = settings.Currency.Trim().ToUpperInvariant();
        var decimals = DonateFeed.Decimals(currency);
        if (!DonateFeed.IsSupported(currency))
        {
            // Before any history lookup, so a currency the widget can't take is never masked by Stripe's answer.
            return new { failure = HomepageCardFailure.Settings };
        }

        var signedIn = CurrentUser.From(context.Http).Id is not null;
        var (outcome, donations) = settings.ShowUserHistory && signedIn ? await DonateFeed.HistoryAsync(context) : (UpstreamOutcome.Ok, []);
        if (outcome == UpstreamOutcome.Refused)
        {
            return new { failure = HomepageCardFailure.Credentials };
        }

        return new
        {
            heading = settings.Heading,
            description = settings.Description,
            currency,
            decimals = decimals.ToString(CultureInfo.InvariantCulture),
            minimum = Units(settings.Minimum, decimals),
            step = decimals == 0 || DonateFeed.WholeUnits(currency) > 1 ? "1" : "0.01",
            minimumText = $"At least {DonateFeed.Format(settings.Minimum, currency)}",
            showHistory = settings.ShowUserHistory && signedIn,
            historyProblem = outcome == UpstreamOutcome.Ok ? null : "Your donations couldn't be loaded right now.",
            historyEmpty = outcome == UpstreamOutcome.Ok && donations.Count == 0,
            history = donations.Select(d => new
            {
                amount = DonateFeed.Format(d.Amount, string.IsNullOrEmpty(d.Currency) ? currency : d.Currency),
                date = d.Created.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            }).ToList(),
        };
    }

    /// <summary>The card itself; Stripe is only asked for someone's own donations, and when they donate.</summary>
    public override Task<bool> ReadsAppAsync(HomepageWidgetContext context) => Task.FromResult(false);

    /// <summary>Organizr's not_empty: the secret key and the product.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, secretKey) = await DonateFeed.ReadSavedAsync(context);
        return string.IsNullOrEmpty(secretKey) ? "homepageDonateSecretToken"
            : string.IsNullOrWhiteSpace(settings.ProductId) ? "homepageDonateProductID"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder) => builder.Services.AddIntegrationClient(DonateFeed.ClientName);

    public override void MapEndpoints(IEndpointRouteBuilder app) =>
        app.MapPost(CheckoutPath, CheckoutAsync).RequireHomepageHeader().WithWidgetErrors(TypeId);

    public override void MapCompat(RouteGroupBuilder api) => DonateCompat.Map(api);

    /// <summary>
    /// The card's Donate button (donate.js): <c>{"amount": "7.50"}</c> (as typed, in the currency's own units) in,
    /// <c>{"url": ...}</c> out, after the card's gate. The amount is read exactly (<see cref="DonateFeed.ParseAmount"/>).
    /// Errors are <c>{"error": "..."}</c> in words the card shows as they are.
    /// </summary>
    internal static async Task<IResult> CheckoutAsync(HttpContext http, HomepageWidgets widgets)
    {
        http.Response.Headers.CacheControl = "no-store";
        var caller = CurrentUser.From(http);
        var (context, failure) = await HomepageGate.CheckAsync(http, widgets.Find(TypeId)!, caller.GroupId);
        if (failure is not null)
        {
            var status = failure.Status == StatusCodes.Status401Unauthorized && caller.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status;
            return Results.Json(new { error = "Donations aren't available to you right now." }, statusCode: status);
        }

        string? text = null;
        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("amount", out var value))
            {
                // Only text: a card from before the amount was sent as typed sent cents as a number, which would
                // read as 100 times the amount. Its page has to be reloaded.
                if (value.ValueKind == JsonValueKind.Number)
                {
                    return Results.Json(new { error = OldPageMessage }, statusCode: StatusCodes.Status409Conflict);
                }

                text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            }
        }
        catch (JsonException)
        {
        }

        var (settings, _) = await DonateFeed.ReadSavedAsync(context!);
        var (amount, invalid) = DonateFeed.ParseAmount(text, settings.Currency);
        if (invalid is not null)
        {
            return Results.Json(new { error = invalid }, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var (checkout, problem) = await DonateFeed.CheckoutAsync(context!, amount);
        return problem switch
        {
            CheckoutProblem.None => Results.Json(new { url = checkout!.Url }),
            CheckoutProblem.Amount => Results.Json(new { error = "That amount isn't allowed. Check the minimum." }, statusCode: StatusCodes.Status422UnprocessableEntity),
            CheckoutProblem.Fraction => Results.Json(new { error = "Donate a whole amount: this currency has no fractions." }, statusCode: StatusCodes.Status422UnprocessableEntity),
            CheckoutProblem.Currency => Results.Json(new { error = "Donations aren't set up for this currency." }, statusCode: StatusCodes.Status409Conflict),
            _ => Results.Json(new { error = "Stripe couldn't start the donation. Try again later." }, statusCode: StatusCodes.Status502BadGateway),
        };
    }

    private static string Units(long amount, int decimals) =>
        decimals == 0 ? amount.ToString(CultureInfo.InvariantCulture) : (amount / 100m).ToString("0.00", CultureInfo.InvariantCulture);
}
