using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Stripe;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>Why a checkout couldn't be made.</summary>
internal enum CheckoutProblem
{
    None,

    /// <summary>Below the minimum, above the maximum, or not a whole number of cents.</summary>
    Amount,

    /// <summary>Stripe refused the secret key.</summary>
    Refused,

    /// <summary>Stripe answered, but not with a checkout.</summary>
    BadAnswer,

    /// <summary>Stripe couldn't be reached.</summary>
    Unreachable,

    /// <summary>A fraction of a currency Stripe only charges in whole units (<see cref="DonateFeed.WholeUnits"/>).</summary>
    Fraction,

    /// <summary>A three-decimal currency, which the Donate widget doesn't take (<see cref="DonateFeed.IsSupported"/>).</summary>
    Currency,
}

/// <summary>Stripe calls for the Donate widget, with the saved settings and secret key read in one snapshot.</summary>
internal static partial class DonateFeed
{
    public const string ClientName = "stripe";

    public const string SuccessPath = "api/v2/homepage/donate/success";

    public const string CancelPath = "api/v2/homepage/donate/cancel";

    // Currencies Stripe counts in whole units (no cents), from its documentation. Not UGX: Stripe still takes its amounts
    // with two decimals (500 is 5 UGX), so it's counted like any two-decimal currency.
    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase)
    {
        "bif", "clp", "djf", "gnf", "jpy", "kmf", "krw", "mga", "pyg", "rwf", "vnd", "vuv", "xaf", "xof", "xpf",
    };

    public static Task<(DonateSettings Settings, string? SecretKey)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<DonateSettings>(DonateSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(DonateSettings.SecretKeySecret, cancellationToken)
        ), cancellationToken);

    public static Task<(DonateSettings Settings, string? SecretKey)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Digits after the decimal point for the currency (0 or 2).</summary>
    public static int Decimals(string currency) => ZeroDecimal.Contains(currency) ? 0 : 2;

    // Two-decimal in Stripe's API, but the decimals are always 00: Stripe can't charge a fraction of them.
    private static readonly HashSet<string> WholeUnitTwoDecimal = new(StringComparer.OrdinalIgnoreCase) { "isk", "ugx" };

    /// <summary>
    /// The smallest amount Stripe can charge in <paramref name="currency"/>, in its API units: 100 for the two-decimal
    /// currencies charged in whole units only (UGX, ISK, so 1.00 steps), else 1.
    /// </summary>
    public static int WholeUnits(string currency) => WholeUnitTwoDecimal.Contains(currency.Trim()) ? 100 : 1;

    // Stripe counts these in thousandths (5.125 KWD is 5125), and charges them in tens of those. The widget's amounts,
    // minimum, history and donate.js all work in hundredths or whole units, so it refuses them rather than get one wrong.
    private static readonly HashSet<string> ThreeDecimal = new(StringComparer.OrdinalIgnoreCase) { "bhd", "jod", "kwd", "omr", "tnd" };

    /// <summary>Whether donations can be taken in <paramref name="currency"/>: not in Stripe's three-decimal currencies.</summary>
    public static bool IsSupported(string currency) => !ThreeDecimal.Contains(currency.Trim());

    public const string UnsupportedCurrency = "Donations in BHD, JOD, KWD, OMR and TND aren't supported: Stripe counts them in thousandths. Pick another currency.";

    /// <summary>
    /// An amount typed in the currency's own units (<c>7.50</c>, <c>300</c>, a decimal comma is fine) in Stripe's units
    /// (750, 300), or why it can't be one. Exact: nothing is rounded, so a fraction the currency can't charge is refused.
    /// </summary>
    public static (long? Amount, string? Error) ParseAmount(string? text, string currency)
    {
        var match = AmountPattern().Match((text ?? string.Empty).Trim());
        if (!match.Success)
        {
            return (null, "Enter an amount, such as 5 or 5.00.");
        }

        var decimals = Decimals(currency);
        var fraction = match.Groups[2].Value.TrimEnd('0');
        if (fraction.Length > decimals || (WholeUnits(currency) > 1 && fraction.Length > 0))
        {
            return (null, decimals == 0 || WholeUnits(currency) > 1
                ? "Donate a whole amount: this currency has no fractions."
                : $"Use at most {decimals} decimal places.");
        }

        var whole = long.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        var units = decimals == 0 ? whole : (whole * 100) + (fraction.Length == 0 ? 0 : int.Parse(fraction.PadRight(2, '0'), NumberStyles.None, CultureInfo.InvariantCulture));
        return (units, null);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^([0-9]{1,9})(?:[.,]([0-9]{1,6}))?$")]
    private static partial System.Text.RegularExpressions.Regex AmountPattern();

    /// <summary>An amount in the smallest unit as text, with the currency code: <c>5.00 USD</c>.</summary>
    public static string Format(long amount, string currency)
    {
        var decimals = Decimals(currency);
        var value = decimals == 0 ? amount : amount / 100m;
        return value.ToString(decimals == 0 ? "0" : "0.00", CultureInfo.InvariantCulture) + " " + currency.ToUpperInvariant();
    }

    public const int HistoryLimit = 20;

    /// <summary>A hosted checkout for <paramref name="amount"/> (smallest unit; null for the minimum). Throws nothing a caller has to catch.</summary>
    public static async Task<(StripeCheckout? Checkout, CheckoutProblem Problem)> CheckoutAsync(HomepageWidgetContext context, long? amount)
    {
        var (settings, secretKey) = await ReadSavedAsync(context);
        if (!IsSupported(settings.Currency))
        {
            return (null, CheckoutProblem.Currency);
        }

        var value = amount ?? settings.Minimum;
        if (value < settings.Minimum || value > DonateSettings.MaxAmount)
        {
            return (null, CheckoutProblem.Amount);
        }

        if (value % WholeUnits(settings.Currency) != 0)
        {
            return (null, CheckoutProblem.Fraction);
        }

        if (string.IsNullOrEmpty(secretKey))
        {
            return (null, CheckoutProblem.Refused);
        }

        var root = OidcFlow.BaseUrl(context.Http);
        try
        {
            var answer = await Client(context.Services).CreateCheckoutAsync(secretKey, settings.ProductId, value, settings.Currency.Trim().ToLowerInvariant(),
                new Uri(root + SuccessPath), new Uri(root + CancelPath), await DonorTags.ForCallerAsync(context.Http, create: true), context.Aborted);
            return answer.Value is { } checkout ? ((StripeCheckout?)checkout, CheckoutProblem.None)
                : Upstream.Failure(answer.Status) == UpstreamOutcome.Refused ? (null, CheckoutProblem.Refused)
                : (null, CheckoutProblem.BadAnswer);
        }
        catch (Exception exception) when (HomepageEndpoints.IsWidgetFailure(exception, context.Http))
        {
            LogFailed(context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DonateFeed)), exception.GetType().Name);
            return (null, Upstream.OutcomeOf(exception) == UpstreamOutcome.Unreachable ? CheckoutProblem.Unreachable : CheckoutProblem.BadAnswer);
        }
    }

    /// <summary>
    /// The caller's own completed donations to the configured product: the checkouts among Stripe's newest
    /// <see cref="StripeClient.RecentWindow"/> that HomePort tagged with their donor tag (<see cref="DonorTags"/>) and the product. Empty
    /// when history is off or the caller isn't a signed-in user. Throws when Stripe can't be reached; the outcome says whether it answered.
    /// </summary>
    public static async Task<(UpstreamOutcome Outcome, IReadOnlyList<StripeDonation> Donations)> HistoryAsync(HomepageWidgetContext context)
    {
        var (settings, secretKey) = await ReadSavedAsync(context);
        if (!settings.ShowUserHistory || string.IsNullOrEmpty(secretKey) || string.IsNullOrWhiteSpace(settings.ProductId) || await DonorTags.ForCallerAsync(context.Http, create: false) is not { } donor)
        {
            return (UpstreamOutcome.Ok, []);
        }

        var answer = await Client(context.Services).ListRecentAsync(secretKey, context.Aborted);
        return answer.Value is { } recent
            ? (UpstreamOutcome.Ok, [.. recent.Where(d => d.Donor == donor && d.Product == settings.ProductId.Trim() && IsPaid(d)).Take(HistoryLimit)])
            : (Upstream.Failure(answer.Status), []);
    }

    /// <summary>
    /// A complete checkout isn't always a paid one: with a delayed payment method (bank debits) it stays <c>unpaid</c> until
    /// the money arrives, or for good if it fails. Only paid ones are donations.
    /// </summary>
    internal static bool IsPaid(StripeDonation donation) => donation.PaymentStatus is "paid" or "no_payment_required";

    private static StripeClient Client(IServiceProvider services) =>
        services.GetRequiredService<IntegrationClients>().Create<StripeClient>(ClientName, StripeClient.Server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stripe couldn't create a checkout ({Error}).")]
    private static partial void LogFailed(ILogger logger, string error);
}
