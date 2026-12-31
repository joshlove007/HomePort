namespace HomePort.Web.Certificates;

/// <summary>
/// HomePort's own certificates (settings section <c>certificates</c>; docs/certificates.md): what there is and which name
/// uses which. Nothing here is secret: private keys are only in <see cref="CertificateFiles"/>, and only
/// <see cref="CertificatesAdmin"/> writes the section.
/// </summary>
internal sealed class CertificateSettings
{
    public const string Section = "certificates";

    public List<StoredCertificate> Items { get; set; } = [];

    /// <summary>The certificate an Admin chose for a name (name to <see cref="StoredCertificate.Id"/>).</summary>
    public Dictionary<string, string> Choices { get; set; } = [];

    /// <summary>The certificate used first for every name it covers that has no choice of its own.</summary>
    public string? DefaultId { get; set; }

    /// <summary>
    /// Key files a change let go of, and when, for <see cref="CertificateHousekeeping"/> to delete. In the same save as that
    /// change, so a crash in between can't leave a removed key behind for good.
    /// </summary>
    public Dictionary<string, DateTime> Discard { get; set; } = [];

    public void Let(string? file, DateTime now)
    {
        if (file is not null)
        {
            Discard[file] = now;
        }
    }

    /// <summary>
    /// As <see cref="Let"/>, for a signing request's key. One that has a certificate was answered after this database was
    /// saved (it's an older backup), so undoing the restore needs it: that key is only moved aside, like any the database
    /// doesn't know.
    /// </summary>
    public void LetRequest(CertificateRequested? request, CertificateFiles files, DateTime now)
    {
        if (request is not null && !files.HasChain(request.File))
        {
            Let(request.File, now);
        }
    }

    /// <summary>Stands for the choices as they are, for a save that refuses to undo someone else's (<see cref="StoredCertificate.Version"/>).</summary>
    public string ChoicesVersion() =>
        string.Join('\n', Choices.OrderBy(choice => choice.Key, StringComparer.Ordinal).Select(choice => $"{choice.Key}={choice.Value}").Append(DefaultId));

    public StoredCertificate? Find(string id) => Items.Find(item => item.Id == id);
}

/// <summary>One certificate: what it serves now, the one before it, and a signing request waiting for its certificate.</summary>
internal sealed class StoredCertificate
{
    /// <summary>A plain name (<see cref="CertificateNames.IsId"/>). Never part of a file path.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Who manages it (<see cref="Data.ItemOwners"/>).</summary>
    public string Owner { get; set; } = "homeport";

    /// <summary>An Admin loaded it, so while it's valid it goes before the others.</summary>
    public bool ByHand { get; set; }

    public CertificateVersion? Current { get; set; }

    /// <summary>The one <see cref="Current"/> replaced, used when that can't be.</summary>
    public CertificateVersion? Previous { get; set; }

    public CertificateRequested? Pending { get; set; }

    /// <summary>Why the last chain sent through the API for <see cref="Pending"/> was refused.</summary>
    public CertificateRefusal? LastRefusal { get; set; }

    /// <summary>
    /// Stands for the keys it has now. A page sends the one it showed with a change that replaces or deletes keys, so an
    /// out-of-date page can't delete one it never showed.
    /// </summary>
    public string Version() => $"{Current?.File}/{Previous?.File}/{Pending?.File}";

    /// <summary>The names of the files this certificate needs.</summary>
    public IEnumerable<string> Files() => new[] { Current?.File, Previous?.File, Pending?.File }.OfType<string>();
}

/// <summary>A certificate as it was added. All of it can be read from the certificate itself.</summary>
internal sealed class CertificateVersion
{
    /// <summary>The name of its files in <see cref="CertificateFiles"/>, made by HomePort.</summary>
    public string File { get; set; } = string.Empty;

    public List<string> Names { get; set; } = [];

    public string Issuer { get; set; } = string.Empty;

    public DateTime NotBefore { get; set; }

    public DateTime NotAfter { get; set; }

    /// <summary>SHA-256 of the certificate, 64 lower-case hex digits.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>"ECDSA P-256", "RSA 2048".</summary>
    public string KeyType { get; set; } = string.Empty;

    /// <summary>One of <see cref="CertificateTrust"/>'s words, as judged when it was added.</summary>
    public string Trust { get; set; } = string.Empty;

    /// <summary>SHA-256 over the stored certificate and its intermediates, so another chain for the same certificate shows.</summary>
    public string Chain { get; set; } = string.Empty;

    /// <summary>The request it answered (<see cref="CertificateRequested.Id"/>), for a <c>PUT</c> that's sent again.</summary>
    public string? RequestId { get; set; }

    /// <summary>It took the place of one with the same names.</summary>
    public bool Routine { get; set; }
}

/// <summary>A key HomePort made and its signing request (public), waiting for the certificate.</summary>
internal sealed class CertificateRequested
{
    /// <summary>Its id in the API: <c>cr_</c> and random hex digits.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The API token that asked for it, for the limit per token.</summary>
    public int? TokenId { get; set; }

    /// <summary>As <see cref="CertificateVersion.File"/>; the certificate that answers the request keeps it.</summary>
    public string File { get; set; } = string.Empty;

    public List<string> Names { get; set; } = [];

    public string Csr { get; set; } = string.Empty;

    public DateTime Created { get; set; }

    public DateTime Expires { get; set; }
}

/// <summary>A chain that was refused: the problem's code and sentence, never anything from the chain itself but its names.</summary>
internal sealed record CertificateRefusal(string Code, string Message, DateTime Time);

/// <summary>Who trusts a certificate, for the page's warnings.</summary>
internal static class CertificateTrust
{
    public const string Public = "public";
    public const string Private = "private";
    public const string SelfSigned = "self-signed";
}
