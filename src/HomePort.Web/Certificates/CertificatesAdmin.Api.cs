using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Gate;
using HomePort.Web.Hosting;

namespace HomePort.Web.Certificates;

/// <summary>What a tool may change through the API (contract C26; docs/admin-api.md, "Certificates"): only the certificates it owns.</summary>
internal static partial class CertificatesAdmin
{
    /// <summary>How long a request made through the API waits. A tool that automates it needs minutes, not weeks.</summary>
    public static readonly TimeSpan ApiRequestLifetime = TimeSpan.FromDays(7);

    public const int MaxRequestsPerToken = 10;

    private static readonly AdminError RequestNotFound = new(StatusCodes.Status404NotFound,
        "That request isn't waiting: it never existed, expired, was replaced, or HomePort lost its key. Make a new one.", Code: "certificates.request-not-found");

    /// <summary>
    /// The signing request for <paramref name="id"/>: the one that's waiting for the same names, or a new one with a
    /// new key.
    /// </summary>
    public static async Task<(CertificateRequested? Request, bool IsNew, AdminError? Error)> AskAsync(
        AdminCall call, string? id, IReadOnlyList<string?>? names, bool newKey, CancellationToken cancellationToken)
    {
        if (NotRigging(call) is { } refused)
        {
            return (null, false, refused);
        }

        if (!CertificateNames.IsId(id))
        {
            return (null, false, Unprocessable("certificates.invalid-id", "id is lowercase letters, digits and dashes, at most 63, and doesn't start with a dash."));
        }

        var wanted = (names ?? []).Select(CertificateNames.Normalize).ToList();
        if (wanted.Count is 0 or > CertificateNames.MaxRequested || wanted.Contains(null))
        {
            return (null, false, Unprocessable("certificates.invalid-names",
                "names is 1 to 100 DNS names, like homepage.example.com, with * only as the whole first label."));
        }

        var asked = wanted.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var domains = await DomainsAsync(call, cancellationToken);
        if (!asked.TrueForAll(name => domains.Exists(domain => IsWithin(name.StartsWith("*.", StringComparison.Ordinal) ? name[2..] : name, domain))))
        {
            return (null, false, Unprocessable("certificates.name-not-allowed",
                "Every name has to be, or be under, HomePort's app domain, its cookie domain or the host of its public address."));
        }

        var settings = await ReadAsync(call, cancellationToken);
        var item = settings.Find(id!);
        if (item is not null && call.MayChange(OwnerOf(item)) is { } notYours)
        {
            return (null, false, notYours);
        }

        // One whose key is gone, after a restore on a new server, isn't waiting: its CSR would be signed for nothing.
        var files = Files(call);
        if (!newKey && item is not null && CertificateOverview.IsWaiting(item, files, call.Now))
        {
            return item.Pending!.Names.ToHashSet(StringComparer.Ordinal).SetEquals(asked)
                ? (item.Pending, false, null)
                : (null, false, new AdminError(StatusCodes.Status409Conflict,
                    "A request with other names is waiting for that id. Send its chain, or ask with newKey true to replace it.", Code: "certificates.request-pending"));
        }

        if (settings.Items.Count(other => other != item && other.Pending?.TokenId == call.Via.TokenId && CertificateOverview.IsWaiting(other, files, call.Now)) >= MaxRequestsPerToken)
        {
            return (null, false, new AdminError(StatusCodes.Status409Conflict,
                $"This token already has {MaxRequestsPerToken} pending requests in HomePort.", Code: "certificates.too-many-requests"));
        }

        if (item is null)
        {
            (item, var error) = New(call, settings, id!);
            if (item is null)
            {
                return (null, false, error);
            }
        }

        return await MakeRequestAsync(call, settings, item, asked, ApiRequestLifetime, cancellationToken) is { } problem
            ? (null, false, problem)
            : (item.Pending, true, null);
    }

    /// <summary>
    /// Puts in the chain for a request. After the first success the request is closed: the same chain is fine again, another
    /// one for the same certificate goes through every check, and anything else is refused.
    /// </summary>
    public static async Task<(CertificateStatus? Applied, AdminError? Error)> SendChainAsync(AdminCall call, string requestId, string pem, CancellationToken cancellationToken)
    {
        if (NotRigging(call) is { } refused)
        {
            return (null, refused);
        }

        var settings = await ReadAsync(call, cancellationToken);
        if (settings.Items.Find(one => one.Pending?.Id == requestId || one.Current?.RequestId == requestId || one.Previous?.RequestId == requestId) is not { } item)
        {
            return (null, RequestNotFound);
        }

        if (call.MayChange(OwnerOf(item)) is { } notYours)
        {
            return (null, notYours);
        }

        var files = Files(call);
        var isOpen = item.Pending?.Id == requestId;
        var closed = isOpen ? null : item.Current?.RequestId == requestId ? item.Current : item.Previous!;
        if (isOpen ? !CertificateOverview.IsWaiting(item, files, call.Now) : files.Check(closed!) is null)
        {
            return (null, RequestNotFound);
        }

        if (CertificateReader.ReadPem(pem) is not { } sent)
        {
            return (null, Unprocessable("certificates.invalid-chain",
                $"chain has to be PEM with only certificates in it, {CertificateReader.MaxCertificates} at most and each one once: the certificate first, then each one's issuer."));
        }

        if (closed is not null)
        {
            var stored = files.ReadChain(closed.File);
            if (stored.Count == sent.Count && stored.Zip(sent).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)))
            {
                return (StatusOf(call, settings, item), null);
            }

            if (closed != item.Current || !stored[0].AsSpan().SequenceEqual(sent[0]))
            {
                return (null, new AdminError(StatusCodes.Status409Conflict, "That request was answered already, with something else. Make a new one.", Code: "certificates.request-used"));
            }
        }

        var file = closed?.File ?? item.Pending!.File;
        if (files.ReadKey(file) is not { } key)
        {
            return (null, RequestNotFound);
        }

        try
        {
            var (certificate, code, problem) = CertificateReader.ReadIssued(
                sent, key, closed?.Names ?? item.Pending!.Names, call.Services.GetRequiredService<CertificateRoots>().Only, call.Now);
            using (certificate)
            {
                if (certificate is null)
                {
                    return (null, Unprocessable(code!, problem!));
                }

                var error = closed is null
                    ? await InstallAsync(call, settings, item, certificate, file, null, cancellationToken)
                    : (await UseChainAsync(call, settings, item, certificate, cancellationToken))?.Error;
                return error is null ? (StatusOf(call, settings, item), null) : (null, error);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Keeps why a chain for an open request was refused, for its state. In a change of its own, since the refused one saved nothing.</summary>
    public static async Task<AdminError?> NoteRefusalAsync(AdminCall call, string requestId, AdminError refusal, CancellationToken cancellationToken)
    {
        var settings = await ReadAsync(call, cancellationToken);
        if (settings.Items.Find(one => one.Pending?.Id == requestId) is { } item && call.MayChange(OwnerOf(item)) is null)
        {
            item.LastRefusal = new CertificateRefusal(refusal.Code!, refusal.Message, call.Now);
            await SaveAsync(call, settings, cancellationToken);
        }

        return null;
    }

    /// <summary>Destroys a certificate with all its keys, or only the previous one. <paramref name="ifMatch"/> has to name what's there now.</summary>
    public static async Task<AdminError?> DeleteAsync(AdminCall call, string id, bool onlyPrevious, string? ifMatch, CancellationToken cancellationToken)
    {
        if (NotRigging(call) is { } refused)
        {
            return refused;
        }

        var settings = await ReadAsync(call, cancellationToken);
        if (settings.Find(id) is not { } item)
        {
            return NoSuch;
        }

        if (call.MayChange(OwnerOf(item)) is { } notYours)
        {
            return notYours;
        }

        // "Whatever is there" isn't enough to destroy a key for.
        if (string.IsNullOrWhiteSpace(ifMatch) || ifMatch.Split(',', StringSplitOptions.TrimEntries).Contains("*"))
        {
            return new AdminError(StatusCodes.Status428PreconditionRequired,
                "Deleting a key can't be undone, so send the certificate's ETag in If-Match (not *).", Code: "precondition-required");
        }

        if (ETags.Mismatch(ETagOf(item, CertificateOverview.IsWaiting(item, Files(call), call.Now)), ifMatch) is { } stale)
        {
            return stale;
        }

        if (await LastOneAsync(call, settings, onlyPrevious ? [item.Previous] : [item.Current, item.Previous], null, cancellationToken) is { } last)
        {
            return last;
        }

        if (!onlyPrevious)
        {
            Remove(call, settings, item);
        }
        else if (item.Previous is { } previous)
        {
            DropPrevious(call, settings, item, previous);
        }
        else
        {
            return new AdminError(StatusCodes.Status404NotFound, "There's no previous certificate to delete.", Code: "certificates.no-previous");
        }

        await SaveAsync(call, settings, cancellationToken);
        return null;
    }

    public static readonly AdminError NoSuch = new(StatusCodes.Status404NotFound, "There's no certificate with that id.", Code: "certificates.not-found");

    /// <summary>
    /// Changes with the certificate, its chain, the previous one and the waiting request, and with nothing else (docs/admin-api.md):
    /// the one from a <c>PUT</c> has to stay good for the <c>DELETE</c> of a compromised key.
    /// </summary>
    public static string ETagOf(StoredCertificate item, bool isWaiting) => ETags.For(new
    {
        item.Id,
        Current = item.Current?.Fingerprint,
        item.Current?.Chain,
        Previous = item.Previous?.Fingerprint,
        Pending = isWaiting ? item.Pending!.Id : null,
    });

    private static CertificateStatus StatusOf(AdminCall call, CertificateSettings settings, StoredCertificate item) =>
        CertificateOverview.Build(settings, Files(call), CertificateOverview.NamesOf(call.Services), call.Now).Certificates.First(row => row.Item == item);

    // The scope is only ever on Rigging's service token. This also keeps out a session, which goes to the page.
    private static AdminError? NotRigging(AdminCall call) =>
        call is { IsToken: true, OwnerScope: ItemOwner.Rigging } && call.Allows(AgentScopes.CertificatesWrite)
            ? null
            : new AdminError(StatusCodes.Status403Forbidden, "Only Rigging's service token changes certificates here. People use the Certificates page.", Code: "auth.forbidden");

    private static ItemOwner OwnerOf(StoredCertificate item) => ItemOwners.Parse(item.Owner) ?? ItemOwner.External;

    private static AdminError Unprocessable(string code, string message) => new(StatusCodes.Status422UnprocessableEntity, message, Code: code);

    private static async Task<List<string>> DomainsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        // Without a change that's waiting: the certificate would stay when that's undone.
        var address = (await Address.AddressInForce.ReadAsync(call.Db, call.Services.GetRequiredService<HomePortOptions>(), cancellationToken)).Settled;
        var gate = await call.Services.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var host = Uri.TryCreate(address.PublicUrl, UriKind.Absolute, out var portal) ? portal.HostName() : null;
        return [.. new[] { gate.AppDomain, address.CookieDomain?.Trim().TrimStart('.'), host }.Select(CertificateNames.Normalize).OfType<string>()];
    }

    private static bool IsWithin(string name, string domain) => name == domain || name.EndsWith("." + domain, StringComparison.Ordinal);
}
