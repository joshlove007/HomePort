using System.Globalization;
using HomePort.Integrations.Stripe;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>
/// The Donate compat routes (docs/spec/api/index.md). <c>GET /api/v2/homepage/donate</c> is the caller's own donation
/// history (<c>[{id, amount, currency, created, status}]</c>, empty while history is off); <c>GET
/// /api/v2/homepage/donate/{amount}</c> (or <c>donate/</c>, for the minimum) and <c>POST /api/v2/homepage/donate</c> (<c>amount</c> in the body) create a Stripe
/// checkout and answer <c>{id, url}</c>, the hosted page to send the donor to. Amounts are in the smallest currency unit
/// (cents); none means the minimum. The success, cancel and error pages are HTML (<see cref="DonatePages"/>). The spec
/// gives none of the shapes.
/// </summary>
internal static class DonateCompat
{
    public const string ConnectionError = "Stripe connection error";

    public const string AmountError = "Donation amount is not valid";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/donate", (Delegate)HistoryAsync).WithWidgetErrors(DonateWidget.TypeId);
        api.MapGet("/homepage/donate/{amount:long}", (Delegate)CheckoutFromPathAsync).WithWidgetErrors(DonateWidget.TypeId);
        api.MapPost("/homepage/donate", (Delegate)CheckoutFromBodyAsync).WithWidgetErrors(DonateWidget.TypeId);
        DonatePages.Map(api);
    }

    internal static async Task<IResult> HistoryAsync(HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var (context, failure) = await GateAsync(http);
        if (context is null)
        {
            return failure!;
        }

        // Routing ignores a trailing slash, but Organizr's "donate/[{amount}]" without an amount is a checkout for the minimum.
        if (http.Request.Path.Value?.EndsWith('/') == true)
        {
            return await CheckoutAsync(context, null);
        }

        var (outcome, donations) = await DonateFeed.HistoryAsync(context);
        return outcome == UpstreamOutcome.Ok
            ? OrganizrResponse.Success(donations.Select(Donation).ToList())
            : OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict);
    }

    internal static async Task<IResult> CheckoutFromPathAsync(long amount, HttpContext http)
    {
        var (context, failure) = await GateAsync(http);
        return context is null ? failure! : await CheckoutAsync(context, amount);
    }

    internal static async Task<IResult> CheckoutFromBodyAsync(HttpContext http)
    {
        var (context, failure) = await GateAsync(http);
        if (context is null)
        {
            return failure!;
        }

        var body = await CompatRequest.ReadAsync(http, http.RequestAborted);
        var text = body.GetValueOrDefault("amount")?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return await CheckoutAsync(context, null);
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            ? await CheckoutAsync(context, amount)
            : OrganizrResponse.Error(AmountError, StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> CheckoutAsync(HomepageWidgetContext context, long? amount)
    {
        context.Http.Response.Headers.CacheControl = "no-store";
        var (checkout, problem) = await DonateFeed.CheckoutAsync(context, amount);
        return problem switch
        {
            CheckoutProblem.None => OrganizrResponse.Success(new { id = checkout!.Id, url = checkout.Url }),
            CheckoutProblem.Amount or CheckoutProblem.Fraction => OrganizrResponse.Error(AmountError, StatusCodes.Status422UnprocessableEntity),
            CheckoutProblem.Currency => OrganizrResponse.Error(DonateFeed.UnsupportedCurrency, StatusCodes.Status409Conflict),
            CheckoutProblem.Unreachable => OrganizrResponse.Error(ConnectionError, StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(ConnectionError, StatusCodes.Status409Conflict),
        };
    }

    /// <summary>The item gate, then the same-origin check: every Donate route calls Stripe.</summary>
    private static async Task<(HomepageWidgetContext? Context, IResult? Failure)> GateAsync(HttpContext http)
    {
        var (context, failure) = await HomepageGate.CheckCompatAsync(http, DonateWidget.TypeId);
        if (failure is not null)
        {
            return (null, failure.ToCompatResult());
        }

        return CompatFormKey.IsSameOrigin(http.Request) ? (context, null) : (null, CompatFormKey.NotAuthorized(http.Request));
    }

    private static object Donation(StripeDonation donation) => new
    {
        id = donation.Id,
        amount = donation.Amount,
        currency = donation.Currency,
        created = donation.Created.ToUnixTimeSeconds(),
        status = donation.PaymentStatus,
    };
}
