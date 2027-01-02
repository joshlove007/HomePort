using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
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

    /// <summary>A null in a stored list says nothing, and would stay in the way of every later change.</summary>
    internal void DropNulls()
    {
        TrustedProxyNetworks?.RemoveAll(entry => entry is null);
        FrameAncestors?.RemoveAll(entry => entry is null);
        AdditionalHosts?.RemoveAll(entry => entry is null);
    }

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

    /// <summary>The API token that started it by itself. Null for an Admin's, which includes a plan they approved.</summary>
    public int? TokenId { get; set; }

    /// <summary>That token's name, or that of the token whose plan an Admin approved.</summary>
    public string? TokenName { get; set; }

    /// <summary>The plan it came from; <see cref="By"/> approved it.</summary>
    public string? PlanId { get; set; }

    /// <summary>What changes in <see cref="Sections"/>, in words.</summary>
    public string? Detail { get; set; }

    /// <summary>What was saved before, to go back to.</summary>
    public AddressValues Previous { get; set; } = new();

    /// <summary>Other settings sections the change covers, as they were before it (<see cref="ITriedSetting"/>).</summary>
    public List<SectionBefore> Sections { get; set; } = [];

    /// <summary>HomePort's names before the change: they still answer while it waits, so the old page can undo it.</summary>
    public List<string> OldHosts { get; set; } = [];

    /// <summary>
    /// The public address before the change, or null when there was none. While the change waits, requests there keep the
    /// old cookies and links (<see cref="AddressSnapshot.PublicUrlFor"/>), and pages open there their live connection.
    /// </summary>
    public string? OldPublicUrl { get; set; }

    /// <summary>The change touches the public address or the proxies, so the confirming request must arrive as it should.</summary>
    public bool ChecksConnection { get; set; }
}

/// <summary>A public host HomePort used over plain http until it moved to https, which was confirmed at <see cref="Until"/>.</summary>
internal sealed record FormerHttpHost(string Host, DateTime Until);

/// <summary>What the stored address section is good for (<see cref="AddressSettings.ReadAsync"/>).</summary>
internal enum AddressRowState
{
    /// <summary>It's whole, or there is none.</summary>
    Readable,

    /// <summary>It can't be read, and a change is known to be waiting: the settings are what HomePort last read.</summary>
    DamagedWhileWaiting,

    /// <summary>Some or all of it can't be read: the settings are what's left.</summary>
    Damaged,
}

/// <param name="Json">As stored; null when there is no row.</param>
internal sealed record AddressRow(AddressSettings Settings, string? Json, AddressRowState State);

/// <summary>A change that waits, as HomePort last read it, for when its row can't be read any more.</summary>
/// <param name="Json">The whole address section.</param>
/// <param name="Tried">What the change wrote to its other sections (<see cref="PendingAddress.Sections"/>), as stored.</param>
internal sealed record KnownTrial(string Json, IReadOnlyDictionary<string, string?> Tried);

/// <summary>
/// The address values as they're saved now, for a decision that stays. What HomePort runs on (<see cref="HomePortOptions.Address"/>)
/// can be a few seconds behind, and includes a change that may still be undone.
/// </summary>
/// <param name="Settled">Without a change that's waiting: what rights go by.</param>
/// <param name="Tried">With it; the same when none is.</param>
internal sealed record AddressInForce(AddressSnapshot Settled, AddressSnapshot Tried)
{
    public IEnumerable<AddressSnapshot> Both => [Settled, Tried];

    /// <summary>HomePort's own public host, now or when a waiting change ends.</summary>
    public bool IsPortalHost(string? host) => host is not null && Both.Any(address => address.PortalHost == host);

    public static async Task<AddressInForce> ReadAsync(HomePortDb db, HomePortOptions options, CancellationToken cancellationToken)
    {
        var settings = (await AddressSettings.ReadAsync(db, cancellationToken, options.KnownTrial)).Settings;
        return new(
            AddressSnapshot.From(options.Compose, new AddressSettings { Saved = settings.Settled }).Snapshot,
            AddressSnapshot.From(options.Compose, new AddressSettings { Saved = settings.Saved }).Snapshot);
    }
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

    /// <summary>How long tokens wait, all of them, after a change one started by itself and nobody kept, so they can't be strung together.</summary>
    public static readonly TimeSpan TokenPause = TimeSpan.FromMinutes(10);

    public const int MaxFormerCookieDomains = 5;

    public const int MaxKept = 10;

    public AddressValues Saved { get; set; } = new();

    public PendingAddress? Pending { get; set; }

    /// <summary>Cookie domains used before, whose copies are expired when a cookie is written or deleted (<see cref="CompatCookies"/>).</summary>
    public List<string> FormerCookieDomains { get; set; } = [];

    /// <summary>Written when a move from http to https is confirmed: what was issued there until then doesn't count any more (<see cref="SessionCookie.PlainCounts"/>).</summary>
    public List<FormerHttpHost> FormerHttp { get; set; } = [];

    /// <summary>When the last change that a token started by itself ended without being kept, for <see cref="TokenPause"/>.</summary>
    public DateTime? TokenTrialEnded { get; set; }

    /// <summary>
    /// The last changes somebody kept (<see cref="PendingAddress.Id"/>), newest first, so one that ended in any other way is known
    /// from one that was kept. More than one: another HomePort on this database can miss a few between two looks.
    /// </summary>
    public List<string> Kept { get; set; } = [];

    /// <summary>The saved values without a waiting change.</summary>
    [JsonIgnore]
    public AddressValues Settled => Pending is { } pending ? pending.Previous ?? new AddressValues() : Saved;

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
            await PutBackAsync(db, before, now, cancellationToken);
        }

        if (Pending?.TokenId is not null)
        {
            TokenTrialEnded = now;
        }

        Undo();
    }

    internal static async Task PutBackAsync(HomePortDb db, SectionBefore before, DateTime now, CancellationToken cancellationToken)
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
    /// The saved section, or an empty one (all Compose values) when there is none or nothing of it can be read: a damaged row
    /// must never keep HomePort from starting. While HomePort runs, <see cref="AddressChanges.ReadAsync"/> is the one to ask.
    /// </summary>
    /// <param name="waiting">The change that's known to be waiting, when there is one.</param>
    public static async Task<AddressRow> ReadAsync(HomePortDb db, CancellationToken cancellationToken, KnownTrial? waiting = null)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Name == Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        var settings = Parse(json).Settings;
        if (json is not null && waiting is not null && EndsNoWait(json))
        {
            settings = FromKnown(waiting.Json, json);
            // Only what still holds what the change wrote goes back: the admin command may have changed it since.
            foreach (var before in settings.Pending?.Sections.ToList() ?? [])
            {
                var now = await db.Settings.AsNoTracking().Where(s => s.Name == before.Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
                if (waiting.Tried.TryGetValue(before.Section, out var wrote) && wrote != now)
                {
                    settings.Pending!.Sections.Remove(before);
                }
            }

            return new(settings, json, AddressRowState.DamagedWhileWaiting);
        }

        return json is null ? new(settings, json, AddressRowState.Readable)
            : new(settings, json, SettingsCheck.CanBeRead(Section, json) ? AddressRowState.Readable : AddressRowState.Damaged);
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
            settings.Saved.DropNulls();
            settings.FormerCookieDomains = [.. (settings.FormerCookieDomains ?? []).Where(domain => domain is not null)];
            settings.FormerHttp = [.. (settings.FormerHttp ?? []).Where(former => former?.Host is not null)];
            settings.Kept = [.. (settings.Kept ?? []).Where(id => id is not null)];
            if (settings.Pending is { } pending)
            {
                pending.Previous ??= new AddressValues();
                pending.Previous.DropNulls();
                pending.OldHosts = [.. (pending.OldHosts ?? []).Where(host => host is not null)];
                pending.Sections = [.. (pending.Sections ?? []).Where(section => section?.Section is not null)];
            }

            return (settings, true);
        }
        catch (JsonException)
        {
            return (new AddressSettings(), false);
        }
    }

    /// <summary>
    /// Whether a change that waits goes on all the same: it only ends with a whole row that says so. HomePort itself always writes
    /// Saved, and an id for Pending.
    /// </summary>
    internal static bool EndsNoWait(string json) =>
        !SettingsCheck.CanBeRead(Section, json) || SettingsJson.ParseObject(json)?.Any(field => field.Key.Equals(nameof(Saved), StringComparison.OrdinalIgnoreCase)) != true ||
        Parse(json).Settings.Pending is { Id.Length: 0 };

    /// <summary>
    /// The section as it was last read (<paramref name="known"/>), for when it's <paramref name="damaged"/> while a change waits. The
    /// values and the change come from there, and so does whatever can't be read any more; the rest stays as it's stored now.
    /// </summary>
    private static AddressSettings FromKnown(string known, string damaged)
    {
        var settings = Parse(known).Settings;
        if (SettingsJson.ParseObject(damaged) is not { } stored || SettingsCheck.LostFields(Section, damaged) is not { } lost)
        {
            return settings;
        }

        var left = new JsonObject();
        foreach (var (name, value) in stored)
        {
            if (!lost.Contains(name) && !Is(name, nameof(Saved)) && !Is(name, nameof(Pending)))
            {
                left[name] = value?.DeepClone();
            }
        }

        var (rest, readable) = Parse(left.ToJsonString());
        if (!readable)
        {
            return settings;
        }

        settings.FormerCookieDomains = Has(nameof(FormerCookieDomains)) ? rest.FormerCookieDomains : settings.FormerCookieDomains;
        settings.FormerHttp = Has(nameof(FormerHttp)) ? rest.FormerHttp : settings.FormerHttp;
        settings.TokenTrialEnded = Has(nameof(TokenTrialEnded)) ? rest.TokenTrialEnded : settings.TokenTrialEnded;
        settings.Kept = Has(nameof(Kept)) ? rest.Kept : settings.Kept;
        foreach (var (name, value) in rest.Other ?? [])
        {
            (settings.Other ??= [])[name] = value;
        }

        return settings;

        static bool Is(string name, string field) => name.Equals(field, StringComparison.OrdinalIgnoreCase);
        bool Has(string field) => left.Any(one => Is(one.Key, field));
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
    private readonly string? _pendingHost;

    private AddressSnapshot(AddressValues values, PendingAddress? pending, IEnumerable<string> formerCookieDomains, IEnumerable<FormerHttpHost> formerHttp)
    {
        PublicUrl = values.PublicUrl;
        TrustedProxyNetworks = (values.TrustedProxyNetworks ?? []).AsReadOnly();
        Networks = [.. (TrustedProxyNetworks.Count > 0 ? TrustedProxyNetworks : HomePortOptions.DefaultTrustedProxyNetworks).Select(System.Net.IPNetwork.Parse)];
        FrameAncestors = (values.FrameAncestors ?? []).AsReadOnly();
        CookieDomain = values.CookieDomain;
        AdditionalHosts = (values.AdditionalHosts ?? []).AsReadOnly();
        PendingHosts = [.. pending?.OldHosts ?? []];
        Waiting = pending is not null;
        PendingUrl = pending?.OldPublicUrl;
        if (Uri.TryCreate(PendingUrl, UriKind.Absolute, out var oldUrl))
        {
            _pendingHost = GateSettings.NormalizeHostName(oldUrl.HostName());
            PendingOrigin = GateFramingRewrite.Origin(oldUrl);
        }

        FormerCookieDomains = [.. formerCookieDomains.Where(domain => !SameDomain(domain, CookieDomain))];
        FormerHttp = [.. formerHttp];
        if (Uri.TryCreate(PublicUrl, UriKind.Absolute, out var url))
        {
            PortalHost = GateSettings.NormalizeHostName(url.HostName());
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

    /// <summary>A change waits to be confirmed.</summary>
    public bool Waiting { get; }

    /// <summary>
    /// HomePort had no public address before the waiting change, so it answered on any name and goes on doing that: nobody
    /// can say which ones people use.
    /// </summary>
    public bool AnyNameWaiting => Waiting && _pendingHost is null;

    /// <summary>The old public address, only while a change waits (<see cref="PendingAddress.OldPublicUrl"/>).</summary>
    public string? PendingUrl { get; }

    /// <summary><see cref="PendingUrl"/>'s origin.</summary>
    public string? PendingOrigin { get; }

    /// <summary>HomePort is at an https address, and no change is waiting that could still take it back to another one.</summary>
    public bool HttpsForGood => IsHttps(PublicUrl) && !(Waiting && !IsHttps(PendingUrl));

    public IReadOnlyList<string> FormerCookieDomains { get; }

    /// <summary><see cref="AddressSettings.FormerHttp"/>.</summary>
    public IReadOnlyList<FormerHttpHost> FormerHttp { get; }

    /// <summary><see cref="PublicUrl"/>'s host, lower case.</summary>
    public string? PortalHost { get; }

    /// <summary><see cref="PublicUrl"/>'s origin.</summary>
    public string? PortalOrigin { get; }

    /// <summary>The usable <see cref="FrameAncestors"/>, normalized.</summary>
    public IReadOnlyList<string> FrameOrigins { get; }

    /// <summary>The Compose values as they are; startup refuses the ones HomePort can't use.</summary>
    public static AddressSnapshot FromCompose(AddressValues compose) => new(compose, null, [], []);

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
            var (value, error) = AddressRules.CookieDomain(domain, inUse: true);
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

        return (new AddressSnapshot(saved.Over(compose), settings.Pending, settings.FormerCookieDomains, settings.FormerHttp), unusable);
    }

    /// <summary>
    /// The public address this request belongs to. While a change waits both the old and the new one are in use, each with
    /// its own cookies and links: the scheme tells them apart, or the host when both have the same scheme, or
    /// the port when they have the same host too.
    /// </summary>
    public string? PublicUrlFor(HttpContext http)
    {
        if (!Waiting)
        {
            return PublicUrl;
        }

        if (IsHttps(PublicUrl) != IsHttps(PendingUrl))
        {
            // A proxy at the old https address may not pass the scheme on. Browsers send __Host- cookies only over https.
            var https = http.Request.IsHttps || (IsHttps(PendingUrl) && HasHostCookie(http.Request));
            return https == IsHttps(PublicUrl) ? PublicUrl : PendingUrl;
        }

        // Not by the request's scheme or a missing port, which a proxy may not pass on.
        var old = _pendingHost != PortalHost
            ? _pendingHost is not null && GateSettings.NormalizeHostName(http.Request.HostName()) == _pendingHost
            : PendingOrigin is not null && PendingOrigin != PortalOrigin &&
              GateFramingRewrite.NormalizeOrigin($"{(IsHttps(PublicUrl) ? Uri.UriSchemeHttps : Uri.UriSchemeHttp)}://{http.Request.Authority()}") == PendingOrigin;
        return old ? PendingUrl : PublicUrl;
    }

    /// <summary>
    /// Whether this request came to the new address of a waiting change between http and https. Browsers don't let an http
    /// page replace a cookie that was set over https, so nothing may be left there under a name the old address uses.
    /// </summary>
    public bool IsOnTrial(HttpContext http) =>
        Waiting && PendingUrl is not null && IsHttps(PublicUrl) != IsHttps(PendingUrl) && PublicUrlFor(http) == PublicUrl;

    internal static bool IsHttps(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static bool HasHostCookie(HttpRequest request) =>
        request.Headers.Cookie.Any(header => (header ?? string.Empty).Split(';', StringSplitOptions.TrimEntries)
            .Any(pair => pair.StartsWith(SessionCookie.SecurePrefix + "homeport", StringComparison.Ordinal)));

    internal static bool SameDomain(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim().TrimStart('.'), (b ?? string.Empty).Trim().TrimStart('.'), StringComparison.OrdinalIgnoreCase);
}
