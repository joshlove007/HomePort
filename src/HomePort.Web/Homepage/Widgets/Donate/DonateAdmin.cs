using HomePort.Data;
using HomePort.Integrations.Stripe;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>
/// What the Donate settings page does, testable without a browser. Anything about money (Stripe's keys, the product, the
/// currency and the minimum) is an admin's, as the keys are in the config API; co-admins change the wording and whether
/// people see their own donations.
/// </summary>
internal static partial class DonateAdmin
{
    public const int MaxTextLength = 500;

    public const int MaxKeyLength = 500;

    /// <summary>Saves the settings and both keys (<c>***Secure***</c> or null keeps a key, empty removes it), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, DonateSettings submitted,
        string? secretKey, string? publicKey, CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<DonateSettings>(DonateSettings.Section, cancellationToken);
        var admin = caller.GroupId == GroupLevels.Admin;
        var next = new DonateSettings
        {
            ProductId = (admin ? submitted.ProductId : stored.ProductId)?.Trim() ?? string.Empty,
            Currency = ((admin ? submitted.Currency : stored.Currency)?.Trim() ?? string.Empty).ToLowerInvariant(),
            Minimum = admin ? submitted.Minimum : stored.Minimum,
            Heading = submitted.Heading?.Trim() ?? string.Empty,
            Description = submitted.Description?.Trim() ?? string.Empty,
            ShowUserHistory = submitted.ShowUserHistory,
        };
        (secretKey, publicKey) = admin ? (secretKey?.Trim(), publicKey?.Trim()) : (null, null);
        if (Validate(next, secretKey, publicKey) is { } invalid)
        {
            return invalid;
        }

        await settings.SaveAsync(DonateSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(DonateSettings.SecretKeySecret, secretKey, cancellationToken);
        await secrets.ApplyAsync(DonateSettings.PublicKeySecret, publicKey, cancellationToken);
        var keys = SecretStore.KeepsStored(secretKey) && SecretStore.KeepsStored(publicKey) ? string.Empty : " and Stripe keys";
        AdminAudit.Add(db, caller, time, "homepage.update", $"Donate settings{keys}");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    internal static AdminError? Validate(DonateSettings settings, string? secretKey, string? publicKey)
    {
        if (settings.ProductId.Length > 0 && !ProductPattern().IsMatch(settings.ProductId))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The product ID looks like prod_ followed by letters and digits.");
        }

        if (!CurrencyPattern().IsMatch(settings.Currency))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The currency is a three-letter code such as usd or eur.");
        }

        if (!DonateFeed.IsSupported(settings.Currency))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, DonateFeed.UnsupportedCurrency);
        }

        if (settings.Minimum is < 1 or > DonateSettings.MaxAmount)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The minimum must be at least 1 (in cents).");
        }

        if (settings.Minimum % DonateFeed.WholeUnits(settings.Currency) != 0)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Stripe only charges whole {settings.Currency.ToUpperInvariant()}, so the minimum must be a multiple of 100 (100 is 1.00).");
        }

        if (settings.Heading.Length > MaxTextLength || settings.Description.Length > MaxTextLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the heading and description to {MaxTextLength} characters each.");
        }

        if ((secretKey?.Length ?? 0) > MaxKeyLength || (publicKey?.Length ?? 0) > MaxKeyLength)
        {
            return AdminError.Invalid("Stripe key");
        }

        return secretKey is { Length: > 0 } key && !SecretStore.KeepsStored(key) && key.StartsWith("pk_", StringComparison.Ordinal)
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, "That's the publishable key. The secret key starts with sk_ (or rk_ for a restricted key).")
            : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("^prod_[A-Za-z0-9]{1,100}$")]
    private static partial System.Text.RegularExpressions.Regex ProductPattern();

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z]{3}$")]
    private static partial System.Text.RegularExpressions.Regex CurrencyPattern();
}
