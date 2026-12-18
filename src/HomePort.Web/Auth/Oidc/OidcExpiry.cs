using System.Globalization;
using System.Security.Cryptography.X509Certificates;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A client secret or certificate that expires soon or already has.</summary>
internal sealed record OidcExpiryWarning(string ProviderId, string Name, string What, DateOnly Expires, int DaysLeft);

/// <summary>Client credential expiry (docs/spec/auth-and-sso.md §6.3): admins are warned 30 days ahead.</summary>
internal static class OidcExpiry
{
    public const int WarnDays = 30;

    /// <summary>Every enabled provider's credential expiry, soonest first. Callers warn when <see cref="OidcExpiryWarning.DaysLeft"/> is at most <see cref="WarnDays"/>.</summary>
    public static IReadOnlyList<OidcExpiryWarning> All(OidcConfig settings, X509Certificate2? entraCertificate, DateTime utcNow)
    {
        var today = DateOnly.FromDateTime(utcNow);
        var found = new List<OidcExpiryWarning>();
        foreach (var preset in OidcPresets.All)
        {
            var provider = settings.GetProvider(preset.Id);
            if (!provider.Enabled || provider.IsPublicClient)
            {
                // A public client has no secret: a date left over from when it had one isn't a warning.
                continue;
            }

            if (preset.IsEntra && provider.UsesCertificate)
            {
                if (entraCertificate is not null)
                {
                    var expires = DateOnly.FromDateTime(entraCertificate.NotAfter.ToUniversalTime());
                    found.Add(new(preset.Id, preset.NameFor(provider), "certificate", expires, expires.DayNumber - today.DayNumber));
                }
            }
            else if (provider.ClientSecretExpiryDate is { } expires)
            {
                found.Add(new(preset.Id, preset.NameFor(provider), "client secret", expires, expires.DayNumber - today.DayNumber));
            }
        }

        return [.. found.OrderBy(w => w.DaysLeft)];
    }

    public static IReadOnlyList<OidcExpiryWarning> Due(OidcConfig settings, X509Certificate2? entraCertificate, DateTime utcNow) =>
        [.. All(settings, entraCertificate, utcNow).Where(w => w.DaysLeft <= WarnDays)];

    /// <summary>
    /// The shape of <c>/launch</c>'s <c>settings.misc.oidcSecretExpiry</c> (docs/spec/api/misc.md, admins only): keyed by
    /// provider id, <c>{name, expires: "YYYY-MM-DD", days}</c> for each enabled provider whose client secret expiry is set.
    /// </summary>
    public static Dictionary<string, object> ForLaunch(OidcConfig settings, DateTime utcNow) =>
        All(settings, null, utcNow)
            .Where(w => w.What == "client secret")
            .ToDictionary(w => w.ProviderId, w => (object)new Dictionary<string, object>
            {
                ["name"] = w.Name,
                ["expires"] = w.Expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["days"] = w.DaysLeft,
            });
}
