using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Certificates;

/// <summary>
/// Every change to HomePort's certificates. Those here are for an Admin on the admin pages who confirmed it's them
/// (<see cref="FreshCode"/>), never a token; those in CertificatesAdmin.Api.cs are for Rigging's token, and end in the same code.
/// All are audited with ids, names, dates and fingerprints only. Run them inside
/// <see cref="AdminWrite"/>, then <see cref="CertificateHousekeeping.RunAsync"/>, which deletes the keys a change let go of
/// once that change is saved.
/// <para>
/// A change to a certificate that's already here takes what the page showed (<c>seen</c>, <see cref="StoredCertificate.Version"/>)
/// and is refused when that's no longer how it is (<see cref="ChangedCode"/>): deleting a key can't be undone.
/// </para>
/// </summary>
internal static partial class CertificatesAdmin
{
    public const int MaxCertificates = 100;

    /// <summary>The refusal's code when something changed since the page showed it.</summary>
    public const string ChangedCode = "certificates.changed";

    /// <summary>
    /// How long a signing request made on the page waits for its certificate. Longer than C26's 7 days for Rigging: a
    /// certificate authority that checks by hand can take weeks.
    /// </summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromDays(30);

    private static readonly AdminError Changed = new(StatusCodes.Status409Conflict,
        "That changed while this page was open, so nothing was done. Check how it is now, then try again.", Code: ChangedCode);

    private static readonly AdminError CouldNotSave = new(StatusCodes.Status500InternalServerError,
        "The certificate couldn't be saved. Check that HomePort can write to its data folder, then try again.", Code: "certificates.not-saved");

    /// <summary>
    /// Whether a page opened at <paramref name="address"/> may send a private key: over HTTPS, or to this computer itself (an
    /// SSH tunnel). Over plain HTTP anyone on the way could read it.
    /// </summary>
    public static bool MaySendKeys(Uri address) => address.Scheme == Uri.UriSchemeHttps || address.IsLoopback;

    /// <summary>
    /// Adds a certificate with its key, or with <paramref name="seen"/> puts it in the place of an existing one, which is
    /// kept as the previous. The same certificate again with another chain only changes the chain.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(AdminCall call, string? id, ReadCertificate certificate, string? seen, string? code, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        id = string.IsNullOrWhiteSpace(id) ? CertificateNames.SuggestId(certificate.Facts.Names) : id.Trim();
        var (item, error) = seen is null ? New(call, settings, id) : Existing(call, settings, id, seen);
        if (item is null)
        {
            return error;
        }

        if (settings.Items.Find(other => other.Current?.Fingerprint == certificate.Facts.Fingerprint && Files(call).Check(other.Current) is not null) is { } same)
        {
            if (same == item && await UseChainAsync(call, settings, item, certificate, cancellationToken) is { } answer)
            {
                return answer.Error;
            }

            return new AdminError(StatusCodes.Status409Conflict, $"That certificate is here already, as \"{same.Id}\".", Code: "certificates.already-here");
        }

        return await InstallAsync(call, settings, item, certificate, CertificateFiles.NewName(), certificate.Key!, cancellationToken);
    }

    /// <summary>
    /// Makes a key and the signing request for it. With <paramref name="seen"/> it's for an existing certificate, which
    /// carries on until the answer is here, and takes the place of a request already waiting.
    /// </summary>
    public static async Task<AdminError?> RequestAsync(AdminCall call, string? id, string? names, string? seen, string? code, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var (wanted, problem) = CertificateNames.Parse(names);
        if (problem is not null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem, Code: "certificates.invalid-names");
        }

        var settings = await ReadAsync(call, cancellationToken);
        id = string.IsNullOrWhiteSpace(id) ? CertificateNames.SuggestId(wanted) : id.Trim();
        var (item, error) = seen is null ? New(call, settings, id) : Existing(call, settings, id, seen);
        if (item is null)
        {
            return error;
        }

        return await MakeRequestAsync(call, settings, item, wanted, RequestLifetime, cancellationToken);
    }

    // A new key and the request for it, in the place of one that was waiting.
    private static async Task<AdminError?> MakeRequestAsync(
        AdminCall call, CertificateSettings settings, StoredCertificate item, List<string> wanted, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var file = CertificateFiles.NewName();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pkcs8 = key.ExportPkcs8PrivateKey();
        try
        {
            Files(call).SaveKey(file, pkcs8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CouldNotSave;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }

        settings.LetRequest(item.Pending, Files(call), call.Now);
        item.LastRefusal = null;
        item.Pending = new CertificateRequested
        {
            Id = "cr_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)),
            TokenId = call.Via.TokenId,
            File = file,
            Names = wanted,
            Csr = SigningRequest(key, wanted),
            Created = call.Now,
            Expires = call.Now + lifetime,
        };
        AdminAudit.Add(call, "certificate.request", $"Certificate '{item.Id}': made a signing request for {CertificateNames.Shorten(wanted, 10)}");
        await SaveAsync(call, settings, cancellationToken);
        return null;
    }

    /// <summary>Puts in the certificate that answers a signing request (PEM or DER, no key).</summary>
    public static async Task<AdminError?> AnswerAsync(AdminCall call, string id, string seen, byte[] certificateFile, string? code, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        var (item, error) = Existing(call, settings, id, seen);
        if (item is null)
        {
            return error;
        }

        if (item.Pending is not { } pending || pending.Expires <= call.Now)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That signing request isn't waiting any more. Make a new one.", Code: "certificates.request-not-found");
        }

        if (Files(call).ReadKey(pending.File) is not { } key)
        {
            return new AdminError(StatusCodes.Status409Conflict,
                "HomePort no longer has the key for this signing request (keys aren't in backups). Make a new request.", Code: "certificates.key-missing");
        }

        try
        {
            var (certificate, problem) = CertificateReader.ReadAnswer(certificateFile, key, call.Now);
            using (certificate)
            {
                if (certificate is null)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, problem!, Code: "certificates.invalid-chain");
                }

                // An authority may add a name (www.), but one that's missing would be missed later.
                if (pending.Names.Except(certificate.Facts.Names).ToList() is { Count: > 0 } missing)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity,
                        $"That certificate doesn't have every name you asked for. Missing: {CertificateNames.Shorten(missing, 10)}.", Code: "certificates.names-mismatch");
                }

                return await InstallAsync(call, settings, item, certificate, pending.File, null, cancellationToken);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Adds intermediates that were missing when the certificate was added, or uses others (PEM or DER, no key). The certificate, its key
    /// and the previous one stay as they are.
    /// </summary>
    public static async Task<AdminError?> AddChainAsync(AdminCall call, string id, string seen, byte[] file, string? code, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        var (item, error) = Existing(call, settings, id, seen);
        if (item is null)
        {
            return error;
        }

        var files = Files(call);
        if (item.Current is not { } current || files.Check(current) is null || files.ReadKey(current.File) is not { } key)
        {
            return new AdminError(StatusCodes.Status409Conflict, "HomePort doesn't have a working certificate here to add them to. Replace it instead.", Code: "certificates.key-missing");
        }

        try
        {
            var (certificate, problem) = CertificateReader.ReadChain(file, files.ReadChain(current.File), key, call.Now);
            using (certificate)
            {
                if (certificate is null)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, problem!, Code: "certificates.invalid-chain");
                }

                return certificate.Chain.Count > 1 && await UseChainAsync(call, settings, item, certificate, cancellationToken) is { } answer
                    ? answer.Error
                    : new AdminError(StatusCodes.Status422UnprocessableEntity,
                        "There's nothing in there that this certificate needs and HomePort doesn't have yet. Look for the intermediate from the authority that issued it.",
                        Code: "certificates.nothing-new");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Stops waiting for a signing request's certificate and deletes its key.</summary>
    public static Task<AdminError?> CancelRequestAsync(AdminCall call, string id, string seen, string? code, CancellationToken cancellationToken) =>
        ChangeAsync(call, id, seen, code, (settings, item) =>
        {
            if (item.Pending is not { } pending)
            {
                return "certificates.request-not-found";
            }

            settings.LetRequest(pending, Files(call), call.Now);
            (item.Pending, item.LastRefusal) = (null, null);
            if (item.Current is null && item.Previous is null)
            {
                Forget(settings, item);
            }

            AdminAudit.Add(call, "certificate.request-cancel", $"Certificate '{id}': cancelled the signing request and deleted its key");
            return null;
        }, null, cancellationToken);

    /// <summary>Removes a certificate, with every key it has.</summary>
    public static Task<AdminError?> RemoveAsync(AdminCall call, string id, string seen, string? code, CancellationToken cancellationToken) =>
        ChangeAsync(call, id, seen, code, (settings, item) =>
        {
            Remove(call, settings, item);
            return null;
        }, (settings, item) => LastOneAsync(call, settings, [item.Current, item.Previous], null, cancellationToken), cancellationToken);

    /// <summary>Drops the certificate kept from before the last replacement, with its key, so nothing can fall back to it.</summary>
    public static Task<AdminError?> DropPreviousAsync(AdminCall call, string id, string seen, string? code, CancellationToken cancellationToken) =>
        ChangeAsync(call, id, seen, code, (settings, item) =>
        {
            if (item.Previous is null)
            {
                return "certificates.no-previous";
            }

            DropPrevious(call, settings, item, item.Previous);
            return null;
        }, (settings, item) => LastOneAsync(call, settings, [item.Previous], null, cancellationToken), cancellationToken);

    /// <summary>
    /// Refuses to let go of the last valid certificate for HomePort's own public name while its https is on: nobody would get in
    /// without a warning, and with HSTS not at all. When none is valid, the last one with a usable key stays, so there's one to
    /// renew. Inside the write, so two at once can't both pass. By the saved setting, not by whether the port is open: a port
    /// that's taken for a moment mustn't let it through. One whose key is gone can always go.
    /// </summary>
    /// <param name="added">The names of a certificate that was just checked and comes in with the same change.</param>
    private static async Task<AdminError?> LastOneAsync(
        AdminCall call, CertificateSettings settings, IReadOnlyList<CertificateVersion?> goes, IReadOnlyList<string>? added, CancellationToken cancellationToken)
    {
        if (goes.All(version => version is null) || !await Https.HttpsSettings.IsOnAsync(call.Db, call.Services.GetRequiredService<Address.AddressChanges>(), cancellationToken))
        {
            return null;
        }

        var usable = UsableCertificates.Of(call.Services);
        var stays = settings.Items.SelectMany(item => new[] { item.Current, item.Previous }).Where(version => version is not null && !goes.Contains(version)).ToList();
        var names = await UsableCertificates.PublicNamesAsync(call.Db, call.Services.GetRequiredService<HomePortOptions>(), call.Services.GetRequiredService<Address.AddressChanges>(), cancellationToken);
        var lost = new List<(string Name, bool Valid)>();
        foreach (var name in names.Where(name => added is null || !CertificateNames.Covers(added, name)))
        {
            var isValid = goes.Any(version => usable.IsValid(version, name));
            if (isValid ? !stays.Exists(version => usable.IsValid(version, name))
                : goes.Any(version => usable.Covers(version, name)) && !stays.Exists(version => usable.Covers(version, name)))
            {
                lost.Add((name, isValid));
            }
        }

        if (lost.Count > 0)
        {
            var both = string.Join(" and ", lost.Select(one => one.Name));
            var last = $"the last {(lost.TrueForAll(one => one.Valid) ? "valid certificate" : "certificate HomePort has")} for {both}, " +
                       $"{(lost.Count > 1 ? "its old and new address" : "its own address")}, and HomePort's own HTTPS is on";
            var message = added is null
                ? $"This is {last}. Add another one for {both} first, or turn HTTPS off."
                : $"This would push out {last}. Keep or install a certificate that covers {both} under another id first, then send this one again.";
            return new AdminError(StatusCodes.Status409Conflict, message, Code: "certificates.last-one")
            {
                Detail = message, Extra = new Dictionary<string, object?> { ["name"] = lost[0].Name },
            };
        }

        return null;
    }

    private static void Remove(AdminCall call, CertificateSettings settings, StoredCertificate item)
    {
        foreach (var file in item.Files())
        {
            settings.Let(file, call.Now);
        }

        Forget(settings, item);
        AdminAudit.Add(call, "certificate.remove", $"Certificate '{item.Id}' and its key{(item.Current is { } current ? $": {Describe(current)}" : string.Empty)}");
    }

    private static void DropPrevious(AdminCall call, CertificateSettings settings, StoredCertificate item, CertificateVersion previous)
    {
        settings.Let(previous.File, call.Now);
        item.Previous = null;
        AdminAudit.Add(call, "certificate.drop-previous", $"Certificate '{item.Id}': previous one and its key, {Describe(previous)}");
    }

    /// <summary>
    /// Saves which certificate each name uses (empty: decided by the rules) and which goes first for the rest.
    /// <paramref name="seen"/> is the <see cref="CertificateSettings.ChoicesVersion"/> the page showed.
    /// </summary>
    public static async Task<AdminError?> SaveChoicesAsync(
        AdminCall call, IReadOnlyDictionary<string, string?> choices, string? defaultId, string seen, string? code, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        if (settings.ChoicesVersion() != seen)
        {
            return Changed;
        }

        defaultId = string.IsNullOrEmpty(defaultId) ? null : defaultId;
        if (defaultId is not null && settings.Find(defaultId) is null)
        {
            return NotFound(defaultId);
        }

        var names = CertificateOverview.NamesOf(call.Services);
        var changes = new List<string>();
        foreach (var (name, id) in choices)
        {
            var before = settings.Choices.GetValueOrDefault(name);
            if ((string.IsNullOrEmpty(id) ? null : id) == before)
            {
                continue;
            }

            if (string.IsNullOrEmpty(id))
            {
                settings.Choices.Remove(name);
                changes.Add($"{name}: automatic");
                continue;
            }

            if (!names.Contains(name))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, $"HomePort doesn't answer to {name} any more. Reload the page.", Code: "certificates.unknown-name");
            }

            if (settings.Find(id) is not { } item)
            {
                return NotFound(id);
            }

            if (!CertificateNames.Covers((item.Current?.Names ?? []).Concat(item.Previous?.Names ?? []), name))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, $"\"{id}\" doesn't cover {name}, so browsers would refuse it there.", Code: "certificates.not-covered");
            }

            settings.Choices[name] = id;
            changes.Add($"{name}: '{id}'");
        }

        if (settings.DefaultId != defaultId)
        {
            settings.DefaultId = defaultId;
            changes.Add(defaultId is null ? "no default" : $"default '{defaultId}'");
        }

        if (changes.Count > 0)
        {
            AdminAudit.Add(call, "certificate.choices", string.Join(", ", changes));
            await SaveAsync(call, settings, cancellationToken);
        }

        return null;
    }

    // The certificate that's in use already, sent again: the last chain that leads to a trusted authority is used, longer or
    // shorter (the longer one of two may go through an older root that expires first). One that doesn't lead there never
    // takes the place of one that does. Null when it's exactly the stored chain.
    private static async Task<ChainAnswer?> UseChainAsync(
        AdminCall call, CertificateSettings settings, StoredCertificate item, ReadCertificate certificate, CancellationToken cancellationToken)
    {
        var (files, current) = (Files(call), item.Current!);
        var here = files.ReadChain(current.File);
        var (isTrusted, wasTrusted) = (certificate.Facts.Trust == CertificateTrust.Public, current.Trust == CertificateTrust.Public);
        var isSame = here.Count == certificate.Chain.Count && here.Zip(certificate.Chain).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second.RawData));
        if (isSame && (wasTrusted || !isTrusted))
        {
            return null;
        }

        if (!isTrusted && wasTrusted)
        {
            return Kept("HomePort kept the intermediates it has. With the ones you uploaded, the certificate doesn't lead to an authority HomePort trusts: one is missing, expired or the wrong one.");
        }

        if (!isTrusted && !certificate.Chain.Any(one => !here.Any(known => known.AsSpan().SequenceEqual(one.RawData))))
        {
            return Kept("HomePort kept the intermediates it has, because your upload has fewer of them. HomePort doesn't know this certificate's authority, so it can't tell whether the shorter chain is complete.");
        }

        try
        {
            files.SaveChain(current.File, certificate.Chain);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ChainAnswer(CouldNotSave);
        }

        (current.Trust, current.Chain) = (certificate.Facts.Trust, ChainHash(certificate));
        AdminAudit.Add(call, "certificate.chain", string.Create(CultureInfo.InvariantCulture, $"Certificate '{item.Id}', intermediates: {certificate.Chain.Count - 1}: {Describe(current)}"));
        await SaveAsync(call, settings, cancellationToken);
        return new ChainAnswer(null);

        static ChainAnswer Kept(string why) => new(new AdminError(StatusCodes.Status409Conflict, why, Code: "certificates.chain-kept"));
    }

    private sealed record ChainAnswer(AdminError? Error);

    private static async Task<AdminError?> InstallAsync(
        AdminCall call, CertificateSettings settings, StoredCertificate item, ReadCertificate certificate, string file, byte[]? key, CancellationToken cancellationToken)
    {
        var files = Files(call);
        // The one before the current one goes, which may be the last for HomePort's own name when the newer ones have other names.
        if (files.Check(item.Current ?? new CertificateVersion()) is not null &&
            await LastOneAsync(call, settings, [item.Previous], certificate.Facts.Names, cancellationToken) is { } last)
        {
            return last;
        }

        try
        {
            if (key is not null)
            {
                files.SaveKey(file, key);
            }

            files.SaveChain(file, certificate.Chain);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (key is not null)
            {
                files.Delete(file);
            }

            return CouldNotSave;
        }

        var facts = certificate.Facts;
        var before = item.Current;
        facts.File = file;
        facts.Chain = ChainHash(certificate);
        facts.Routine = before is not null && before.Names.ToHashSet(StringComparer.Ordinal).SetEquals(facts.Names);
        if (item.Pending?.File == file)
        {
            // This answers its request.
            facts.RequestId = item.Pending.Id;
            (item.Pending, item.LastRefusal) = (null, null);
        }

        // One without its key is no use to fall back to; then the one before it stays.
        if (before is not null && files.Check(before) is not null)
        {
            settings.Let(item.Previous?.File, call.Now);
            item.Previous = before;
        }
        else
        {
            settings.Let(before?.File, call.Now);
        }

        item.Current = facts;
        item.ByHand = !call.IsToken;
        AdminAudit.Add(call, facts.Routine ? "certificate.renew" : "certificate.install", $"Certificate '{item.Id}': {Describe(facts)}");
        await SaveAsync(call, settings, cancellationToken);
        return null;
    }

    private static async Task<AdminError?> ChangeAsync(
        AdminCall call, string id, string seen, string? code, Func<CertificateSettings, StoredCertificate, string?> change,
        Func<CertificateSettings, StoredCertificate, Task<AdminError?>>? check, CancellationToken cancellationToken)
    {
        if (await RefusedAsync(call, code, cancellationToken) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        var (item, error) = Existing(call, settings, id, seen);
        if (item is null)
        {
            return error;
        }

        if (check is not null && await check(settings, item) is { } no)
        {
            return no;
        }

        if (change(settings, item) is { } problem)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That's gone already. Reload the page.", Code: problem);
        }

        await SaveAsync(call, settings, cancellationToken);
        return null;
    }

    private static async Task<AdminError?> RefusedAsync(AdminCall call, string? code, CancellationToken cancellationToken) =>
        call.IsToken || call.Caller.IsScopedToken || call.Via.Kind != AdminVia.Ui || call.Caller.GroupId != GroupLevels.Admin
            ? new AdminError(StatusCodes.Status403Forbidden, "Only an Admin on the Certificates page can change certificates.", Code: "certificates.admin-only")
            : await call.ConfirmAsync(ConfirmGroup.Addresses, cancellationToken, code, ConfirmNeed.SecondStep);

    private static (StoredCertificate? Item, AdminError? Error) New(AdminCall call, CertificateSettings settings, string id)
    {
        if (!CertificateNames.IsId(id))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"A certificate's name is lowercase letters, digits and dashes, at most {CertificateNames.MaxIdLength}, like \"wildcard\" or \"homepage\".", Code: "certificates.invalid-id"));
        }

        if (settings.Find(id) is not null)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict,
                $"There's already a certificate called \"{id}\". Pick another name, or use Replace in its menu.", Code: "certificates.id-taken"));
        }

        if (settings.Items.Count >= MaxCertificates)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, $"HomePort keeps at most {MaxCertificates} certificates. Remove one first.", Code: "certificates.too-many"));
        }

        var item = new StoredCertificate { Id = id, Owner = ItemOwners.Name(call.OwnerForNew), ByHand = !call.IsToken };
        settings.Items.Add(item);
        return (item, null);
    }

    private static (StoredCertificate? Item, AdminError? Error) Existing(AdminCall call, CertificateSettings settings, string id, string seen) =>
        settings.Find(id) is not { } item ? (null, NotFound(id))
        : call.MayChange(ItemOwners.Parse(item.Owner) ?? ItemOwner.External) is { } refused ? (null, refused)
        : item.Version() != seen ? (null, Changed)
        : (item, null);

    private static AdminError NotFound(string id) =>
        new(StatusCodes.Status404NotFound, $"The certificate \"{id}\" is gone. Reload the page.", Code: "certificates.not-found");

    private static void Forget(CertificateSettings settings, StoredCertificate item)
    {
        settings.Items.Remove(item);
        foreach (var name in settings.Choices.Where(choice => choice.Value == item.Id).Select(choice => choice.Key).ToList())
        {
            settings.Choices.Remove(name);
        }

        settings.DefaultId = settings.DefaultId == item.Id ? null : settings.DefaultId;
    }

    private static string ChainHash(ReadCertificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData([.. certificate.Chain.SelectMany(one => SHA256.HashData(one.RawData))]));

    private static string SigningRequest(ECDsa key, List<string> names)
    {
        var subject = new X500DistinguishedNameBuilder();
        // Authorities go by the names below; some want a common name as well, which holds at most 64 characters.
        if (names.Find(name => name.Length <= 64) is { } common)
        {
            subject.AddCommonName(common);
        }

        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        var alternatives = new SubjectAlternativeNameBuilder();
        names.ForEach(alternatives.AddDnsName);
        request.CertificateExtensions.Add(alternatives.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(Integrations.CustomCertificateAuthority.ServerAuthenticationOid)], critical: false));
        return request.CreateSigningRequestPem() + "\n";
    }

    // The fingerprint in pairs, as openssl and browsers show it: the audit log masks 64 hex digits in one run as a secret.
    private static string Describe(CertificateVersion version) => string.Create(CultureInfo.InvariantCulture,
        $"{CertificateNames.Shorten(version.Names, 10)}, from {version.Issuer}, valid until {version.NotAfter:yyyy-MM-dd}, SHA-256 {string.Join(':', version.Fingerprint.ToUpperInvariant().Chunk(2).Select(pair => new string(pair)))}");

    private static CertificateFiles Files(AdminCall call) => call.Services.GetRequiredService<CertificateFiles>();

    private static Task<CertificateSettings> ReadAsync(AdminCall call, CancellationToken cancellationToken) =>
        call.Services.GetRequiredService<SettingsStore>().GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);

    private static Task SaveAsync(AdminCall call, CertificateSettings settings, CancellationToken cancellationToken) =>
        call.Services.GetRequiredService<SettingsStore>().SaveAsync(CertificateSettings.Section, settings, cancellationToken);
}
