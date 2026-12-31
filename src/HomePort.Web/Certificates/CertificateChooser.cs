namespace HomePort.Web.Certificates;

/// <summary>A certificate HomePort can serve right now: what its files say, for the versions whose key is here.</summary>
internal sealed record ServableCertificate(string Id, bool ByHand, CertificateVersion? Current, CertificateVersion? Previous);

/// <summary>Why a name uses the certificate it does (or none).</summary>
internal enum ChoiceReason
{
    /// <summary>No certificate covers the name.</summary>
    None,

    /// <summary>An Admin chose it for this name.</summary>
    Chosen,

    /// <summary>An Admin made it the one to use first.</summary>
    Default,

    /// <summary>It's the only valid one that covers the name.</summary>
    OnlyOne,

    /// <summary>An Admin loaded it by hand.</summary>
    ByHand,

    /// <summary>It has the exact name; the others only a wildcard.</summary>
    ExactName,

    /// <summary>It's valid the longest (or first by id when they're alike in everything).</summary>
    LastsLongest,

    /// <summary>It isn't valid now, but nothing that covers the name is.</summary>
    NothingValid,
}

/// <param name="IsPrevious">The certificate's previous version is used, because its current one can't be.</param>
/// <param name="Overruled">An Admin chose another certificate for this name, but it can't be used for it now.</param>
internal sealed record CertificateChoice(string Name, string? Id, CertificateVersion? Version, bool IsPrevious, ChoiceReason Reason, bool Overruled);

/// <summary>
/// Which certificate a name uses (docs/certificates.md, "Which certificate a name uses"; contract C26). One that's valid now always
/// goes before one that isn't, even one an Admin chose. Then: the one chosen for the name, the default, one loaded by hand,
/// an exact name before a wildcard, and the one that lasts longest.
/// </summary>
internal static class CertificateChooser
{
    public static bool IsValid(CertificateVersion version, DateTime now) => version.NotBefore <= now && now < version.NotAfter;

    public static CertificateChoice Choose(string name, IEnumerable<ServableCertificate> certificates, string? chosenId, string? defaultId, DateTime now)
    {
        var options = certificates.Select(certificate => VersionFor(certificate, name, now)).OfType<Option>()
            .OrderByDescending(o => o.Valid)
            .ThenByDescending(o => o.Id == chosenId)
            .ThenByDescending(o => o.Id == defaultId)
            .ThenByDescending(o => o.Valid && o.ByHand)
            .ThenByDescending(o => o.Exact)
            .ThenByDescending(o => o.Version.NotAfter)
            .ThenBy(o => o.Id, StringComparer.Ordinal)
            .ToList();
        if (options.Count == 0)
        {
            return new CertificateChoice(name, null, null, false, ChoiceReason.None, chosenId is not null);
        }

        var best = options[0];
        var next = options.Count > 1 && options[1].Valid == best.Valid ? options[1] : null;
        var reason = !best.Valid ? ChoiceReason.NothingValid
            : best.Id == chosenId ? ChoiceReason.Chosen
            : best.Id == defaultId ? ChoiceReason.Default
            : next is null ? ChoiceReason.OnlyOne
            : best.ByHand != next.ByHand ? ChoiceReason.ByHand
            : best.Exact != next.Exact ? ChoiceReason.ExactName
            : ChoiceReason.LastsLongest;
        return new CertificateChoice(name, best.Id, best.Version, best.IsPrevious, reason, chosenId is not null && best.Id != chosenId);
    }

    // The current version; the previous one only when the current one can't be used for the name or isn't valid and the
    // previous one still is.
    private static Option? VersionFor(ServableCertificate certificate, string name, DateTime now)
    {
        var current = Of(certificate.Current, isPrevious: false);
        var previous = Of(certificate.Previous, isPrevious: true);
        return current is null || (!current.Valid && previous is { Valid: true }) ? previous ?? current : current;

        Option? Of(CertificateVersion? version, bool isPrevious) =>
            version is not null && CertificateNames.Covers(version.Names, name)
                ? new Option(certificate.Id, certificate.ByHand, version, isPrevious, IsValid(version, now), version.Names.Contains(name))
                : null;
    }

    private sealed record Option(string Id, bool ByHand, CertificateVersion Version, bool IsPrevious, bool Valid, bool Exact);
}
