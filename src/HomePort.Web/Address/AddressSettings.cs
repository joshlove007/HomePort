using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Address;

/// <summary>
/// The five address and network settings. In the saved section null means "use the Compose value"
/// (<c>HomePort__...</c>), and an empty value means none.
/// </summary>
internal sealed class AddressValues
{
    public string? PublicUrl { get; set; }

    public List<string>? TrustedProxyNetworks { get; set; }

    public List<string>? FrameAncestors { get; set; }

    public string? CookieDomain { get; set; }

    public List<string>? AdditionalHosts { get; set; }

    [JsonIgnore]
    public bool IsEmpty => PublicUrl is null && TrustedProxyNetworks is null && FrameAncestors is null && CookieDomain is null && AdditionalHosts is null;

    /// <summary>A copy that can be changed on its own (the lists are replaced, never edited).</summary>
    public AddressValues Copy() => (AddressValues)MemberwiseClone();

    /// <summary>These values, with <paramref name="compose"/> where one isn't set here.</summary>
    public AddressValues Over(AddressValues compose) => new()
    {
        PublicUrl = PublicUrl ?? compose.PublicUrl,
        TrustedProxyNetworks = TrustedProxyNetworks ?? compose.TrustedProxyNetworks,
        FrameAncestors = FrameAncestors ?? compose.FrameAncestors,
        CookieDomain = CookieDomain ?? compose.CookieDomain,
        AdditionalHosts = AdditionalHosts ?? compose.AdditionalHosts,
    };
}

/// <summary>A change that undoes itself at <see cref="Until"/> unless an Admin confirms it.</summary>
internal sealed class PendingAddress
{
    public string Id { get; set; } = string.Empty;

    public DateTime Until { get; set; }

    /// <summary>The one extension to <see cref="AddressSettings.ConfirmWithinOnceReached"/> was given.</summary>
    public bool Extended { get; set; }

    public string? By { get; set; }

    /// <summary>What was saved before, to go back to.</summary>
    public AddressValues Previous { get; set; } = new();

    /// <summary>Other settings sections the change covers, as they were before it (<see cref="ITriedSetting"/>).</summary>
    public List<SectionBefore> Sections { get; set; } = [];

    /// <summary>HomePort's names before the change: they still answer while it waits, so the old page can undo it.</summary>
    public List<string> OldHosts { get; set; } = [];

    /// <summary>
    /// The public address's origin before the change, port included: pages open there keep their live connection while it
    /// waits, also behind a proxy that passes the host on without its port.
    /// </summary>
    public string? OldOrigin { get; set; }

    /// <summary>The change touches the public address or the proxies, so the confirming request must arrive as it should.</summary>
    public bool ChecksConnection { get; set; }
}

/// <summary>
/// Settings section <c>address</c> (Admin &gt; Address and network, docs/deploy.md "Address and network"): one row, so the
/// values and the change waiting to be confirmed are always saved together. Fields this version doesn't know are kept.
/// </summary>
internal sealed class AddressSettings
{
    public const string Section = "address";

    /// <summary>How long an unconfirmed change stays.</summary>
    public static readonly TimeSpan ConfirmWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long it stays, counted from the save, once a page was asked for at the new address the way it should arrive:
    /// signing in there with a second factor takes a while.
    /// </summary>
    public static readonly TimeSpan ConfirmWithinOnceReached = TimeSpan.FromMinutes(5);

    public const int MaxFormerCookieDomains = 5;

    public AddressValues Saved { get; set; } = new();

    public PendingAddress? Pending { get; set; }

    /// <summary>Cookie domains used before, whose copies are expired when a cookie is written or deleted (<see cref="CompatCookies"/>).</summary>
    public List<string> FormerCookieDomains { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>
    /// <see cref="Undo"/>, with the other sections the change covers put back too. The caller saves this section in the
    /// same transaction.
    /// </summary>
    public async Task UndoAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var before in Pending?.Sections ?? [])
        {
            var row = await db.Settings.FindAsync([before.Section], cancellationToken);
            if (row is not null)
            {
                await db.Entry(row).ReloadAsync(cancellationToken);
            }

            if (before.Json is null)
            {
                if (row is not null)
                {
                    db.Settings.Remove(row);
                }
            }
            else if (row is null)
            {
                db.Settings.Add(new SettingsSection { Name = before.Section, Json = before.Json, Updated = now });
            }
            else
            {
                (row.Json, row.Updated) = (before.Json, now);
            }
        }

        Undo();
    }

    /// <summary>Goes back to what was saved before the waiting change.</summary>
    public void Undo()
    {
        if (Pending is { } pending)
        {
            Saved = pending.Previous ?? new AddressValues();
            Pending = null;
        }
    }

    /// <summary>
    /// The saved section and its JSON, or an empty one (all Compose values) when there is none or it can't be read:
    /// a damaged row must never keep HomePort from starting.
    /// </summary>
    public static async Task<(AddressSettings Settings, string? Json, bool Readable)> ReadAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Name == Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        var (settings, readable) = Parse(json);
        return (settings, json, readable);
    }

    internal static (AddressSettings Settings, bool Readable) Parse(string? json)
    {
        if (json is null)
        {
            return (new AddressSettings(), true);
        }

        try
        {
            var settings = (AddressSettings?)SettingsStore.Deserialize(json, typeof(AddressSettings)) ?? new AddressSettings();
            settings.Saved ??= new AddressValues();
            settings.FormerCookieDomains ??= [];
            if (settings.Pending is { } pending)
            {
                pending.OldHosts ??= [];
                pending.Sections ??= [];
            }

            return (settings, true);
        }
        catch (JsonException)
        {
            return (new AddressSettings(), false);
        }
    }

    /// <summary>
    /// Before HomePort answers its first request (and for the <c>admin</c> command): the saved values over the Compose
    /// ones. A change whose time ran out while HomePort was down is undone first, so whatever starts next finds the old
    /// values. When the database can't be written, <see cref="AddressChanges"/> tries that again.
    /// </summary>
    public static async Task LoadAsync(IServiceProvider services, HomePortOptions options, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var (settings, _, _) = await ReadAsync(db, cancellationToken);
        if (settings.Pending is { } pending && now >= pending.Until)
        {
            settings.Undo();
            try
            {
                await AddressChanges.UndoExpiredAsync(scope.ServiceProvider, pending.Id, now, cancellationToken);
            }
            catch (Exception exception) when (exception is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
            {
                // Used from here on all the same.
            }
        }

        options.Apply(AddressSnapshot.From(options.Compose, settings).Snapshot);
    }
}

/// <summary>
/// The values in use, swapped as one (<see cref="HomePortOptions.Apply"/>). Never changed after it's made, so code that
/// took one sees values that belong together.
/// </summary>
internal sealed class AddressSnapshot
{
    private AddressSnapshot(AddressValues values, PendingAddress? pending, IEnumerable<string> formerCookieDomains)
    {
        PublicUrl = values.PublicUrl;
        TrustedProxyNetworks = (values.TrustedProxyNetworks ?? []).AsReadOnly();
        Networks = [.. (TrustedProxyNetworks.Count > 0 ? TrustedProxyNetworks : HomePortOptions.DefaultTrustedProxyNetworks).Select(System.Net.IPNetwork.Parse)];
        FrameAncestors = (values.FrameAncestors ?? []).AsReadOnly();
        CookieDomain = values.CookieDomain;
        AdditionalHosts = (values.AdditionalHosts ?? []).AsReadOnly();
        PendingHosts = [.. pending?.OldHosts ?? []];
        PendingOrigin = pending?.OldOrigin;
        FormerCookieDomains = [.. formerCookieDomains.Where(domain => !SameDomain(domain, CookieDomain))];
        if (Uri.TryCreate(PublicUrl, UriKind.Absolute, out var url))
        {
            PortalHost = GateSettings.NormalizeHostName(url.IdnHost);
            PortalOrigin = GateFramingRewrite.Origin(url);
        }

        FrameOrigins = [.. FrameAncestors.Select(GateFramingRewrite.NormalizeOrigin).OfType<string>()];
    }

    public string? PublicUrl { get; }

    public IList<string> TrustedProxyNetworks { get; }

    /// <summary><see cref="TrustedProxyNetworks"/> parsed, or loopback when none are set.</summary>
    public IReadOnlyList<System.Net.IPNetwork> Networks { get; }

    public IList<string> FrameAncestors { get; }

    public string? CookieDomain { get; }

    public IList<string> AdditionalHosts { get; }

    /// <summary>Names that only answer while a change waits to be confirmed.</summary>
    public IReadOnlyList<string> PendingHosts { get; }

    /// <summary>The old public address's origin, only while a change waits (<see cref="PendingAddress.OldOrigin"/>).</summary>
    public string? PendingOrigin { get; }

    public IReadOnlyList<string> FormerCookieDomains { get; }

    /// <summary><see cref="PublicUrl"/>'s host, lower case.</summary>
    public string? PortalHost { get; }

    /// <summary><see cref="PublicUrl"/>'s origin.</summary>
    public string? PortalOrigin { get; }

    /// <summary>The usable <see cref="FrameAncestors"/>, normalized.</summary>
    public IReadOnlyList<string> FrameOrigins { get; }

    /// <summary>The Compose values as they are; startup refuses the ones HomePort can't use.</summary>
    public static AddressSnapshot FromCompose(AddressValues compose) => new(compose, null, []);

    /// <summary>
    /// <paramref name="settings"/> over <paramref name="compose"/>. A saved value HomePort can't use (edited by hand, say)
    /// gives way to the Compose one, and its name is returned.
    /// </summary>
    public static (AddressSnapshot Snapshot, IReadOnlyList<string> Unusable) From(AddressValues compose, AddressSettings settings)
    {
        var saved = settings.Saved.Copy();
        var unusable = new List<string>();
        if (saved.PublicUrl is { } url)
        {
            var (value, error) = AddressRules.PublicUrl(url);
            saved.PublicUrl = Usable(value, error, AddressRules.PublicUrlField);
        }

        if (saved.TrustedProxyNetworks is { } networks)
        {
            var (value, error) = AddressRules.Networks(networks, networks);
            saved.TrustedProxyNetworks = Usable(value, error, AddressRules.NetworksField);
        }

        if (saved.FrameAncestors is { } sites)
        {
            var (value, error) = AddressRules.FrameSites(sites);
            saved.FrameAncestors = Usable(value, error, AddressRules.FrameSitesField);
        }

        if (saved.CookieDomain is { } domain)
        {
            var (value, error) = AddressRules.CookieDomain(domain);
            saved.CookieDomain = Usable(value, error, AddressRules.CookieDomainField);
        }

        if (saved.AdditionalHosts is { } hosts)
        {
            var (value, error) = AddressRules.Hosts(hosts);
            saved.AdditionalHosts = Usable(value, error, AddressRules.HostsField);
        }

        T? Usable<T>(T value, string? error, string field)
            where T : class
        {
            if (error is null)
            {
                return value;
            }

            unusable.Add(field);
            return null;
        }

        return (new AddressSnapshot(saved.Over(compose), settings.Pending, settings.FormerCookieDomains), unusable);
    }

    internal static bool SameDomain(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim().TrimStart('.'), (b ?? string.Empty).Trim().TrimStart('.'), StringComparison.OrdinalIgnoreCase);
}
