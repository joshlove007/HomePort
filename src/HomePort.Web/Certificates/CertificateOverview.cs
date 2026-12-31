using HomePort.Data;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;

namespace HomePort.Web.Certificates;

/// <summary>A certificate's state, in contract C26's words.</summary>
internal static class CertificateState
{
    public const string Ok = "ok";
    public const string Pending = "pending";
    public const string NeedsCertificate = "needs-certificate";
    public const string Expired = "expired";

    /// <summary>Its request is still open, but the last chain sent for it was refused.</summary>
    public const string Refused = "refused";
}

/// <param name="Current">What the current certificate's files say, or null when it can't be served (its key isn't here).</param>
/// <param name="Previous">The same for the previous one.</param>
/// <param name="HasPendingKey">Whether its signing request is waiting: it hasn't expired and its key is here.</param>
/// <param name="UsedFor">HomePort's names that use it.</param>
internal sealed record CertificateStatus(
    StoredCertificate Item, CertificateVersion? Current, CertificateVersion? Previous, bool HasPendingKey, string State, IReadOnlyList<string> UsedFor)
{
    /// <summary>The certificate that's used: the current one, or the previous one when that can't be.</summary>
    public bool UsesPrevious { get; init; }

    /// <summary>The current certificate's key is here but its public file isn't usable.</summary>
    public bool OnlyChainLost { get; init; }
}

/// <summary>All of HomePort's certificates, and which of its names uses which and why.</summary>
internal sealed record CertificateOverview(CertificateSettings Settings, IReadOnlyList<CertificateStatus> Certificates, IReadOnlyList<CertificateChoice> Names)
{
    /// <summary>Keys no certificate here uses, waiting to be deleted.</summary>
    public IReadOnlyList<KeysAside> Aside { get; init; } = [];

    public static async Task<CertificateOverview> ReadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);
        return Build(settings, services.GetRequiredService<CertificateFiles>(), NamesOf(services), services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
    }

    public static CertificateOverview Build(CertificateSettings settings, CertificateFiles files, IReadOnlyList<string> names, DateTime now)
    {
        var servable = settings.Items.ToDictionary(item => item, item => new ServableCertificate(
            item.Id, item.ByHand, item.Current is { } current ? files.Check(current) : null, item.Previous is { } previous ? files.Check(previous) : null));
        var choices = names.Select(name =>
            CertificateChooser.Choose(name, servable.Values, settings.Choices.GetValueOrDefault(name), settings.DefaultId, now)).ToList();
        var rows = settings.Items.OrderBy(item => item.Id, StringComparer.Ordinal).Select(item =>
        {
            var (current, previous) = (servable[item].Current, servable[item].Previous);
            var usesPrevious = previous is not null && CertificateChooser.IsValid(previous, now) && (current is null || !CertificateChooser.IsValid(current, now));
            var hasPendingKey = IsWaiting(item, files, now);
            // About the current certificate, even while the previous one stands in for it: it still has to be replaced.
            var state = current is not null ? (CertificateChooser.IsValid(current, now) ? CertificateState.Ok : CertificateState.Expired)
                : item.Current is null && hasPendingKey ? (item.LastRefusal is null ? CertificateState.Pending : CertificateState.Refused)
                : CertificateState.NeedsCertificate;
            return new CertificateStatus(item, current, previous, hasPendingKey, state, [.. choices.Where(c => c.Id == item.Id).Select(c => c.Name)])
            {
                UsesPrevious = usesPrevious || (current is null && previous is not null),
                OnlyChainLost = current is null && item.Current is { } lost && HasKey(files, lost.File),
            };
        }).ToList();
        return new CertificateOverview(settings, rows, choices) { Aside = files.Aside() };
    }

    /// <summary>The names that have a valid certificate now and wouldn't without <paramref name="row"/>'s, or only without its previous one.</summary>
    public IReadOnlyList<string> Losing(CertificateStatus row, bool onlyPrevious, DateTime now)
    {
        var rest = Certificates.Where(other => other != row).Select(other => new ServableCertificate(other.Item.Id, other.Item.ByHand, other.Current, other.Previous))
            .Append(new ServableCertificate(row.Item.Id, row.Item.ByHand, onlyPrevious ? row.Current : null, null)).ToList();
        return [.. Names.Where(choice => choice.Version is { } version && CertificateChooser.IsValid(version, now) &&
            (CertificateChooser.Choose(choice.Name, rest, null, null, now).Version is not { } other || !CertificateChooser.IsValid(other, now))).Select(choice => choice.Name)];
    }

    /// <summary>The names HomePort answers to that a certificate can have: its own, then those of the gate's apps.</summary>
    public static IReadOnlyList<string> NamesOf(IServiceProvider services)
    {
        var options = services.GetRequiredService<HomePortOptions>();
        var own = options.AdditionalHosts.Prepend(Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) ? portal.HostName() : null);
        var apps = services.GetRequiredService<GateConfig>().Routes.Where(route => route.PathPrefix is null).Select(route => route.Host).Order(StringComparer.Ordinal);
        return [.. own.Concat(apps).Select(CertificateNames.Normalize).OfType<string>().Where(name => name != "localhost").Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Whether a certificate for its signing request can still be used. One without its key (after a restore) isn't waiting any more.</summary>
    public static bool IsWaiting(StoredCertificate item, CertificateFiles files, DateTime now) =>
        item.Pending is { } pending && pending.Expires > now && HasKey(files, pending.File);

    private static bool HasKey(CertificateFiles files, string file)
    {
        var key = files.ReadKey(file);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        return key is not null;
    }
}
