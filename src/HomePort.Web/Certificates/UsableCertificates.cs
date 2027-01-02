using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Hosting;

namespace HomePort.Web.Certificates;

/// <summary>
/// Whether HomePort has a certificate for a name that browsers take: it's valid now, its chain still passes HomePort's rules and
/// its key is here. Reads the files, so only for decisions, not for every request.
/// </summary>
internal sealed class UsableCertificates(CertificateFiles files, CertificateRoots roots, DateTime now)
{
    public static UsableCertificates Of(IServiceProvider services) => new(
        services.GetRequiredService<CertificateFiles>(), services.GetRequiredService<CertificateRoots>(), services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);

    /// <summary>It covers the name and its key is here, valid or not.</summary>
    public bool Covers(CertificateVersion? version, string name) =>
        version is not null && files.Check(version) is { } facts && CertificateNames.Covers(facts.Names, name);

    public bool IsValid(CertificateVersion? version, string name) =>
        Covers(version, name) && CertificateReader.StillPasses(files.ReadChain(version!.File), version.Trust, roots.Only, now);

    public bool HasValid(CertificateSettings settings, string name) => settings.Items.Exists(item => IsValid(item.Current, name) || IsValid(item.Previous, name));

    /// <summary>
    /// HomePort's own public name as saved, after the one before a change that may still be undone. Read inside the write that depends
    /// on it, not from the values in use, which can be seconds behind.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PublicNamesAsync(HomePortDb db, HomePortOptions options, AddressChanges changes, CancellationToken cancellationToken)
    {
        var settings = (await changes.ReadAsync(db, cancellationToken)).Settings;
        return [.. new[] { settings.Pending?.OldPublicUrl, AddressSnapshot.From(options.Compose, settings).Snapshot.PublicUrl }
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var portal) ? CertificateNames.Normalize(portal.HostName()) : null).OfType<string>().Distinct(StringComparer.Ordinal)];
    }
}
