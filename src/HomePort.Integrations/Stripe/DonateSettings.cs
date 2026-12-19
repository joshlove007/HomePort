namespace HomePort.Integrations.Stripe;

/// <summary>
/// The Donate widget's settings, section <c>homepage.donate</c> (names and the Organizr keys they come from are the
/// importer's contract in docs/import.md). Stripe's keys are secrets, never stored here.
/// </summary>
public sealed class DonateSettings
{
    public const string Section = "homepage.donate";

    /// <summary>The Stripe secret key (<c>sk_...</c> or a restricted <c>rk_...</c> key), sent from the server only.</summary>
    public const string SecretKeySecret = "homepage.donate.secretKey";

    /// <summary>Organizr's publishable key. HomePort redirects to Stripe's hosted checkout and doesn't need it; kept from the import.</summary>
    public const string PublicKeySecret = "homepage.donate.publicKey";

    public const int MaxAmount = 99_999_999;

    /// <summary>The Stripe product donations are booked against (<c>prod_...</c>).</summary>
    public string ProductId { get; set; } = string.Empty;

    public string Heading { get; set; } = "Support this server";

    public string Description { get; set; } = "Donations help keep everything running. Thank you!";

    /// <summary>The smallest donation, in the currency's smallest unit (cents).</summary>
    public int Minimum { get; set; } = 100;

    /// <summary>Show signed-in people the donations they made while signed in to HomePort.</summary>
    public bool ShowUserHistory { get; set; }

    /// <summary>HomePort's own (Organizr has no setting): a three-letter ISO currency code Stripe accepts.</summary>
    public string Currency { get; set; } = "usd";
}
