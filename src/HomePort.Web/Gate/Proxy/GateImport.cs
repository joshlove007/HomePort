using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>One app of an import file (docs/gate.md "Importing gate rules"). A field left out keeps the app's current value.</summary>
internal sealed class GateImportApp
{
    public string? Host { get; set; }
    public string? Upstream { get; set; }
    public string? Mode { get; set; }
    public JsonElement? Group { get; set; }
    public List<string>? AllowUsers { get; set; }
    public List<JsonElement>? AllowGroups { get; set; }
    public List<string>? LanNetworks { get; set; }
    public List<string>? SignInPaths { get; set; }
    public List<GateImportPath>? Paths { get; set; }
    public bool? AcceptAnyCertificate { get; set; }
    public bool? AllowLocalBackend { get; set; }
    public bool? PreserveHost { get; set; }
    public bool? Enabled { get; set; }

    // Format 1.1 from here on.
    public bool? HostOnlyCookie { get; set; }
    public string? Framing { get; set; }
    public List<string>? ExtraFrameAncestors { get; set; }
    public bool? FixHttpRedirects { get; set; }

    /// <summary>Send the app who's signed in (<c>Remote-User</c> and the other identity headers). Turning it on is High risk.</summary>
    public bool? IdentityHeaders { get; set; }
    public bool? InjectBar { get; set; }
    public string? ForwardCookies { get; set; }
    public List<string>? CookieAllowList { get; set; }
    public int? ActivityTimeoutSeconds { get; set; }

    /// <summary>0 puts back the gate's default.</summary>
    public int? ConnectTimeoutSeconds { get; set; }

    /// <summary>0 means no limit.</summary>
    public int? MaxRequestBodyMegabytes { get; set; }

    /// <summary>Headers to add, set or remove, in order; <c>[]</c> clears them. Any change is High risk.</summary>
    public List<GateImportHeader>? HeaderRules { get; set; }

    /// <summary>Show the app on the start page or in the menu (<see cref="GatedApp.ShowOnStartPage"/>).</summary>
    public bool? ShowOnStartPage { get; set; }

    /// <summary>
    /// The owner's own id for the app (a Rigging app id); <c>""</c> clears it. Only a token limited to one owner sets it
    /// (<see cref="AdminCall.MaySetOwnerRef"/>); not part of an import file people write. <c>null</c> clears it too, so
    /// whether it was sent at all is <see cref="OwnerRefSent"/>.
    /// </summary>
    public string? OwnerRef
    {
        get => _ownerRef;
        set => (_ownerRef, OwnerRefSent) = (value, true);
    }

    private string? _ownerRef;

    [JsonIgnore]
    internal bool OwnerRefSent { get; private set; }

    /// <summary>The 1.1 fields this app uses, by their names in the file.</summary>
    internal IEnumerable<string> NewerFields()
    {
        (string Name, bool Set)[] fields =
        [
            ("hostOnlyCookie", HostOnlyCookie is not null), ("framing", Framing is not null), ("extraFrameAncestors", ExtraFrameAncestors is not null),
            ("fixHttpRedirects", FixHttpRedirects is not null), ("injectBar", InjectBar is not null), ("forwardCookies", ForwardCookies is not null),
            ("identityHeaders", IdentityHeaders is not null),
            ("cookieAllowList", CookieAllowList is not null), ("activityTimeoutSeconds", ActivityTimeoutSeconds is not null),
            ("connectTimeoutSeconds", ConnectTimeoutSeconds is not null), ("maxRequestBodyMegabytes", MaxRequestBodyMegabytes is not null),
            ("headerRules", HeaderRules is not null), ("showOnStartPage", ShowOnStartPage is not null),
        ];
        return fields.Where(field => field.Set).Select(field => field.Name);
    }
}

internal sealed class GateImportPath
{
    public string? Prefix { get; set; }
    public string? Access { get; set; }
    public JsonElement? Group { get; set; }
}

/// <summary>
/// A header rule as a file or the API writes it: <c>{ "on": "response", "action": "set", "name": "Referrer-Policy", "value": "same-origin" }</c>.
/// A secret's value reads back as <c>***Secure***</c>; only <c>PATCH /gate/apps/{id}</c> takes a new one.
/// </summary>
internal sealed class GateImportHeader
{
    public string? On { get; set; }
    public string? Action { get; set; }
    public string? Name { get; set; }
    public string? Value { get; set; }
    public bool Secret { get; set; }

    /// <summary>It carries a secret's own text, which only a direct change may: files get shared, and plans are kept and shown.</summary>
    internal bool HasPlainSecret => Secret && !SecretStore.KeepsStored(Value) && Value.Trim(' ').Length > 0;
}

internal sealed class GateImportFile
{
    public string? Format { get; set; }
    public List<string>? LanNetworks { get; set; }
    public string? AppPort { get; set; }
    public List<GateImportApp>? Apps { get; set; }
}

/// <summary>What an import does (or did) to one app: <c>Add</c>, <c>Update</c> or <c>No change</c>.</summary>
/// <param name="ChangesAccess">The change is High risk: it decides who gets in (a new app, or an update to its mode, groups, allow lists, LAN networks or path rules), turns identity headers on or changes its header rules.</param>
public sealed record GateImportChange(string Host, string Action, string Details, bool ChangesAccess = false);

/// <param name="LanChange">What changes for the whole gate: its LAN networks, and the port its apps are on.</param>
/// <summary>The outcome of an import, previewed or applied. Nothing is applied while <see cref="Errors"/> has any.</summary>
public sealed record GateImportPlan(IReadOnlyList<GateImportChange> Changes, string? LanChange, IReadOnlyList<string> Errors)
{
    /// <summary>Why nothing was imported, when it's not about the file.</summary>
    internal AdminError? Refusal { get; init; }
}

/// <summary>
/// Imports gate rules from a small JSON format (docs/gate.md "Importing gate rules"): apps by host, upstream, group, allow
/// lists by name, mode (LAN-only included) and path rules. Apps already gated are updated, others added, none removed.
/// Every app goes through the same checks as the admin form. Admin only; audited.
/// </summary>
internal static class GateImport
{
    /// <summary>The format this HomePort writes in examples and reads in full.</summary>
    public const string Format = "homeport-gate/1.1";

    /// <summary>The first format: everything but open mode and the fields <see cref="GateImportApp.NewerFields"/> lists.</summary>
    public const string Format1 = "homeport-gate/1";

    /// <summary>The largest file, uploaded (streamed in chunks).</summary>
    public const int MaxLength = 1_000_000;

    /// <summary>
    /// The most that may be pasted. A pasted text goes to the server in one message of the live connection, at up to 6
    /// bytes a character (escaped control characters), and must stay well under its limit (UiSetup); bigger files are
    /// uploaded.
    /// </summary>
    public const int MaxPasteLength = 64_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    /// <summary>
    /// What importing <paramref name="text"/> would do, worked out by importing it inside a transaction that is always
    /// rolled back, so the preview runs exactly the checks the real import does.
    /// </summary>
    public static async Task<GateImportPlan> PreviewAsync(HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, string? text) =>
        (await PreviewAsync(db, caller, time, options, text, call: null)).Plan;

    /// <summary><see cref="PreviewAsync(HomePortDb, CurrentUser, TimeProvider, HomePortOptions, string?)"/> through the admin API, with the refusal the import would answer.</summary>
    public static async Task<(GateImportPlan Plan, AdminError? Error)> PreviewAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, string? text, AdminCall? call)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            // Nothing stays, so nobody has to confirm anything.
            return await ImportAsync(db, caller, time, options, text, (_, _) => Task.FromResult<AdminError?>(null), call);
        }
        finally
        {
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Imports <paramref name="text"/>. Run it in one transaction (<see cref="AdminWrite"/>): on any error the caller rolls
    /// everything back. Returns the plan and, when nothing may be applied, the error. Through the admin API
    /// (<paramref name="call"/>), an app the call may not change (<see cref="AdminCall.MayChange"/>) refuses the whole file,
    /// new apps belong to <see cref="AdminCall.OwnerForNew"/> and the audit entries say which token made them.
    /// <paramref name="confirm"/> runs once for each group that something in it asks for (<see cref="GateAdmin.Asks"/>).
    /// </summary>
    public static async Task<(GateImportPlan Plan, AdminError? Error)> ImportAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, HomePortOptions options, string? text, Func<ConfirmGroup, CancellationToken, Task<AdminError?>> confirm, AdminCall? call = null)
    {
        void Audit(string action, string detail)
        {
            if (call is null)
            {
                AdminAudit.Add(db, caller, time, action, detail);
            }
            else
            {
                AdminAudit.Add(call, action, detail);
            }
        }

        AdminError? ownerRefusal = null;
        if (caller.GroupId != GroupLevels.Admin)
        {
            return (new GateImportPlan([], null, ["Only an Admin can import gate rules."]), AdminError.NotAuthorized);
        }

        var (file, readError) = Read(text);
        if (file is null)
        {
            return Failed([], null, [readError!]);
        }

        var errors = new List<string>();
        var changes = new List<GateImportChange>();
        var settings = new SettingsStore(db, time);
        string? lanChange = null;
        string? portChange = null;
        var asks = new SortedSet<ConfirmGroup>();
        var loosens = new List<GateLoosened>();
        var lanBefore = await GateAdmin.LanAsync(db, CancellationToken.None);
        var lanReplaced = false;
        if (file.LanNetworks is { } lanList)
        {
            var lan = lanList.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            if (GateRules.ParseNetworks(lan).Invalid is { } bad)
            {
                errors.Add($"lanNetworks: not a LAN network: {bad}");
            }
            else if (GateRules.TooWideError(lan, gate.LanNetworks) is { } tooWide)
            {
                errors.Add($"lanNetworks: {tooWide}");
            }
            else
            {
                if (!(gate.LanNetworks ?? []).SequenceEqual(lan, StringComparer.Ordinal))
                {
                    if (GateRules.AddsNetworks(lan, gate.LanNetworks))
                    {
                        asks.Add(ConfirmGroup.Addresses);
                    }

                    gate.LanNetworks = lan;
                    await settings.SaveAsync(GateSettings.Section, gate);
                    lanReplaced = true;
                    lanChange = $"The gate's LAN networks become {(lan.Count == 0 ? "none" : string.Join(", ", lan))}.";
                }
            }
        }

        if (file.AppPort is not null)
        {
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            if (GateSettings.ParsePort(file.AppPort) is not { } port)
            {
                errors.Add("appPort: use \"homeport\" (HomePort's own port) or \"standard\" (443, or 80 over http).");
            }
            else if (gate.AppPort != port)
            {
                if (GateAdmin.PortMoves(gate, port, options))
                {
                    asks.Add(ConfirmGroup.Addresses);
                }

                var tabs = await GateAdmin.SetAppPortAsync(db, settings, gate, port, options);
                portChange = $"Apps are reached on {GateAdmin.PortWords(port)}{(tabs == 0 ? string.Empty : $", and the addresses of {tabs} tab(s) change with it")}.";
                lanChange = lanChange is null ? portChange : $"{lanChange} {portChange}";
            }
        }

        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username }).ToListAsync();
        var groups = await db.Groups.AsNoTracking().Select(g => new { g.Id, g.Name }).ToListAsync();
        var gateNames = new GateNames([.. groups.OrderBy(g => g.Id).Select(g => (g.Id, g.Name))], users.ToDictionary(u => u.Id, u => u.Username));
        // The LAN networks the gate will use (the file's, when it gives them), for what the preview says about LAN clients.
        var gateLan = GateRules.ParseNetworks((await settings.GetAsync<GateSettings>(GateSettings.Section)).LanNetworks?.OfType<string>() ?? []).Networks;
        var userIds = users.Select(u => u.Id).ToHashSet();
        var groupIds = groups.Select(g => g.Id).ToHashSet();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (item, index) in (file.Apps ?? []).Select((item, index) => (item, index)))
        {
            var label = string.IsNullOrWhiteSpace(item.Host) ? $"apps[{index}]" : item.Host.Trim();
            var problems = new List<string>();
            var host = GateRules.NormalizeAppHost(item.Host);
            if (host is null)
            {
                errors.Add($"{label}: the host must be a host name like sonarr.example.com.");
                continue;
            }

            if (!seen.Add(host))
            {
                errors.Add($"{label}: listed more than once.");
                continue;
            }

            // HomePort's own host is never an app of the file's (path-mode apps live there; the form refuses it).
            if (Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) && host == GateSettings.NormalizeHostName(portal.HostName()))
            {
                errors.Add($"{host}: that is HomePort's own host; it can't be gated.");
                continue;
            }

            // Only an app with a host of its own: path-mode apps share HomePort's host and are the tab editor's.
            var existing = await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Host == host && a.PathPrefix == null);
            if (existing is not null && call?.MayChange(existing.Owner) is { } refusal)
            {
                ownerRefusal ??= refusal;
                errors.Add($"{host}: {refusal.Message}");
                continue;
            }

            if (item.OwnerRefSent && (call is null ? NoOwnerRef : call.MaySetOwnerRef(item.OwnerRef)) is { } badRef)
            {
                ownerRefusal ??= badRef;
                errors.Add($"{host}: {badRef.Message}");
                continue;
            }

            var form = existing is null
                ? new GateAppForm { Host = host, MinGroupId = GroupLevels.Admin }
                : GateAdmin.ToForm(existing, userIds, groupIds);
            if (existing is null && string.IsNullOrWhiteSpace(item.Upstream))
            {
                problems.Add("a new app needs an upstream, such as http://192.168.1.10:8989.");
            }

            problems.AddRange((item.HeaderRules ?? []).Where(rule => rule.HasPlainSecret).Select(rule => $"{rule.Name}: {NoPlainSecret}"));
            ApplyFields(item, form, [.. users.Select(u => (u.Id, u.Username))], [.. groups.Select(g => (g.Id, g.Name))], problems);
            if (problems.Count > 0)
            {
                errors.AddRange(problems.Select(problem => $"{host}: {problem}"));
                continue;
            }

            var (app, changed, error) = await GateAdmin.StageAppAsync(db, time, options, form);
            if (error is not null)
            {
                errors.Add($"{host}: {error.Message}");
                continue;
            }

            SetOwnerRef(item, app!, changed);

            if (changed is { Count: 0 })
            {
                changes.Add(new GateImportChange(host, "No change", string.Empty));
                continue;
            }

            if (changed is null && call is not null)
            {
                app!.Owner = call.OwnerForNew;
            }

            var opening = GateAdmin.Opening(db, app!);
            var loosened = GateAdmin.Loosened(db, app!, lanBefore, gateLan);
            asks.UnionWith(GateAdmin.Asks(db, app!, loosened));
            if (loosened is not null)
            {
                loosens.Add(loosened);
            }

            await db.SaveChangesAsync();
            Audit(changed is null ? "gate.app.create" : "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
            foreach (var (action, detail) in opening?.Entries ?? [])
            {
                Audit(action, detail(app));
            }

            changes.Add(changed is null
                ? new GateImportChange(host, "Add", Summary(app, gateNames, gateLan), ChangesAccess: true)
                : new GateImportChange(host, "Update", Changes(changed, app, gateNames, gateLan),
                    ChangesAccess: TouchesAccess(changed, app) || TurnsOnIdentityHeaders(changed, app) || ChangesHeaders(changed)));
        }

        if (errors.Count > 0)
        {
            var failed = Failed(changes, lanChange, errors);
            return ownerRefusal is null ? failed : (failed.Item1, ownerRefusal);
        }

        call?.LoosenedNotes?.AddRange(loosens);
        if (await GateAdmin.ConfirmAsync(asks, GateLoosened.All(loosens), confirm, CancellationToken.None) is { } unconfirmed)
        {
            return (Failed(changes, lanChange, [unconfirmed.Message]).Item1 with { Refusal = unconfirmed }, unconfirmed);
        }

        var added = changes.Count(c => c.Action == "Add");
        var updated = changes.Count(c => c.Action == "Update");
        Audit("gate.import", string.Create(CultureInfo.InvariantCulture,
            $"Imported gate rules: {added} added, {updated} updated, {changes.Count - added - updated} unchanged{(lanReplaced ? ", LAN networks replaced" : string.Empty)}{(portChange is null ? string.Empty : $", apps on {GateAdmin.PortWords(GateSettings.ParsePort(file.AppPort)!.Value)}")}"));
        await db.SaveChangesAsync();
        return (new GateImportPlan(changes, lanChange, []), null);
    }

    /// <summary>The refusal for an <c>ownerRef</c> in a file imported on the gate page: only a token limited to one owner sets one.</summary>
    private static readonly AdminError NoOwnerRef = new(StatusCodes.Status422UnprocessableEntity,
        "Only a token limited to one owner (a service such as Rigging) sets ownerRef, its own id for an app.", Code: "owner.ref-needs-owner");

    /// <summary>
    /// Puts <paramref name="item"/>'s <c>ownerRef</c> (already allowed) on <paramref name="app"/>, and counts it among an
    /// existing app's <paramref name="changed"/> fields when it's new.
    /// </summary>
    internal static void SetOwnerRef(GateImportApp item, GatedApp app, List<string>? changed)
    {
        if (!item.OwnerRefSent || AdminCall.OwnerRefValue(item.OwnerRef) == app.OwnerRef)
        {
            return;
        }

        app.OwnerRef = AdminCall.OwnerRefValue(item.OwnerRef);
        changed?.Add(nameof(GatedApp.OwnerRef));
    }

    /// <summary>
    /// Applies <paramref name="text"/> as <paramref name="caller"/> (re-read first; one transaction, committed only
    /// without problems), then runs <paramref name="reload"/> so the gate uses it. The plan has no errors only when the
    /// commit and the reload both worked.
    /// </summary>
    public static async Task<GateImportPlan> ApplyAsync(
        IServiceScopeFactory scopes, CurrentUser caller, TimeProvider time, HomePortOptions options, Func<Task> reload, string? text, Confirmation confirmation)
    {
        GateImportPlan? plan = null;
        AdminError? error;
        try
        {
            error = await Components.Admin.AdminPage.RunAsCallerAsync(scopes, caller, time, async (services, current) =>
            {
                var call = AdminCall.ForPage(services, current) with { Confirmation = confirmation };
                (plan, var importError) = await ImportAsync(call.Db, current, time, options, text, (group, token) => call.ConfirmAsync(group, token));
                return importError;
            });
        }
        catch (Exception)
        {
            return new GateImportPlan([], null, ["The import couldn't be saved, so nothing changed. Try again."]);
        }

        if (error is not null || plan is null)
        {
            return plan is { Errors.Count: > 0 } ? plan : new GateImportPlan([], null, [error?.Message ?? "Nothing was imported."]);
        }

        try
        {
            await reload();
        }
        catch (Exception)
        {
            return plan with
            {
                Errors = ["The import was saved, but the running gate couldn't load it. Reload this page to check the apps, then save the gate settings or restart HomePort to apply them."],
            };
        }

        return plan;
    }

    /// <summary>
    /// Puts the fields <paramref name="item"/> gives on <paramref name="form"/> (a field left out keeps the form's value),
    /// in the import file's words; what can't be read goes to <paramref name="problems"/>. The form's own checks run later.
    /// </summary>
    internal static void ApplyFields(GateImportApp item, GateAppForm form, IReadOnlyList<(int Id, string Username)> users, IReadOnlyList<(int Id, string Name)> groups, List<string> problems)
    {
        var groupIds = groups.Select(g => g.Id).ToHashSet();
        form.BackendUrl = item.Upstream ?? form.BackendUrl;
        form.AllowLocalBackend = item.AllowLocalBackend ?? form.AllowLocalBackend;
        form.AcceptAnyCertificate = item.AcceptAnyCertificate ?? form.AcceptAnyCertificate;
        form.PreserveHost = item.PreserveHost ?? form.PreserveHost;
        form.Enabled = item.Enabled ?? form.Enabled;
        form.HostOnlyCookie = item.HostOnlyCookie ?? form.HostOnlyCookie;
        form.FixHttpRedirects = item.FixHttpRedirects ?? form.FixHttpRedirects;
        form.ShowOnStartPage = item.ShowOnStartPage ?? form.ShowOnStartPage;
        form.SendIdentityHeaders = item.IdentityHeaders ?? form.SendIdentityHeaders;
        form.InjectBar = item.InjectBar ?? form.InjectBar;
        form.ActivityTimeoutSeconds = item.ActivityTimeoutSeconds ?? form.ActivityTimeoutSeconds;
        if (item.ConnectTimeoutSeconds is { } connect)
        {
            form.ConnectTimeoutSeconds = connect == 0 ? null : connect;
        }

        if (item.MaxRequestBodyMegabytes is { } megabytes)
        {
            form.MaxRequestBodyMegabytes = megabytes == 0 ? null : megabytes;
        }

        if (item.Framing is not null)
        {
            if (ParseFraming(item.Framing) is { } framing)
            {
                form.Framing = framing;
            }
            else
            {
                problems.Add($"framing \"{item.Framing}\" isn't app-decides, app-or-homeport, allow-homeport or only-homeport.");
            }
        }

        if (item.ForwardCookies is not null)
        {
            if (ParseForwardCookies(item.ForwardCookies) is { } forwarding)
            {
                form.ForwardCookies = forwarding;
            }
            else
            {
                problems.Add($"forwardCookies \"{item.ForwardCookies}\" isn't all or only-named.");
            }
        }

        form.ExtraFrameAncestors = JoinEntries(item.ExtraFrameAncestors, "extraFrameAncestors", problems) ?? form.ExtraFrameAncestors;
        form.CookieAllowList = JoinEntries(item.CookieAllowList, "cookieAllowList", problems) ?? form.CookieAllowList;
        if (item.Mode is not null)
        {
            if (ParseMode(item.Mode) is { } mode)
            {
                form.Mode = mode;
            }
            else
            {
                problems.Add($"mode \"{item.Mode}\" isn't gate, lan, lan-only, paths or open.");
            }
        }

        if (item.Group is { } group)
        {
            if (GroupId(group, groups.Select(g => (g.Id, g.Name))) is { } id)
            {
                form.MinGroupId = id;
            }
            else
            {
                problems.Add($"group {group.GetRawText()} isn't a group number or name.");
            }
        }

        if (item.AllowUsers is { } names)
        {
            var ids = new List<int>();
            foreach (var name in names)
            {
                // Users are value tuples: FirstOrDefault would hand back (0, null) for a name nobody has.
                if (users.Where(u => string.Equals(u.Username, name?.Trim(), StringComparison.OrdinalIgnoreCase)).Select(u => (int?)u.Id).FirstOrDefault() is { } userId)
                {
                    ids.Add(userId);
                }
                else
                {
                    problems.Add($"there is no user \"{name}\".");
                }
            }

            form.AllowedUserIds = ids;
        }

        if (item.AllowGroups is { } allowGroups)
        {
            var ids = new List<int>();
            foreach (var entry in allowGroups)
            {
                if (GroupId(entry, groups.Select(g => (g.Id, g.Name))) is { } id && groupIds.Contains(id))
                {
                    ids.Add(id);
                }
                else
                {
                    problems.Add($"there is no group {entry.GetRawText()}.");
                }
            }

            form.AllowedGroupIds = ids;
        }

        if (item.HeaderRules is { } headers)
        {
            form.HeaderRules = [];
            foreach (var header in headers)
            {
                var (direction, action) = (GateHeaderRules.ParseDirection(header.On), GateHeaderRules.ParseAction(header.Action));
                if (direction is null)
                {
                    problems.Add($"header rule {header.Name}: on \"{header.On}\" isn't request or response.");
                }

                if (action is null)
                {
                    problems.Add($"header rule {header.Name}: action \"{header.Action}\" isn't set, add or remove.");
                }

                if (action == GateHeaderAction.Remove && (header.Value is not null || header.Secret))
                {
                    problems.Add($"header rule {header.Name}: remove takes no value.");
                }

                form.HeaderRules.Add(new GateHeaderRule
                {
                    Direction = direction ?? GateHeaderDirection.Request, Action = action ?? GateHeaderAction.Set, Name = header.Name ?? string.Empty,
                    Value = header.Value, Secret = header.Secret,
                });
            }
        }

        form.LanCidrs = item.LanNetworks is { } networks ? string.Join(", ", networks) : form.LanCidrs;
        form.PathPrefixes = item.SignInPaths is { } prefixes ? string.Join(", ", prefixes) : form.PathPrefixes;
        if (item.Paths is { } paths)
        {
            form.PathRules = [];
            foreach (var path in paths)
            {
                var access = ParseAccess(path.Access);
                int? ruleGroup = null;
                if (access is null)
                {
                    problems.Add($"path {path.Prefix}: access \"{path.Access}\" isn't public, sign-in, lan-only or app.");
                }

                if (path.Group is { } value && access == GatePathAccess.SignIn)
                {
                    ruleGroup = GroupId(value, groups.Select(g => (g.Id, g.Name)));
                    if (ruleGroup is null)
                    {
                        problems.Add($"path {path.Prefix}: group {value.GetRawText()} isn't a group number or name.");
                    }
                }
                else if (path.Group is not null)
                {
                    problems.Add($"path {path.Prefix}: only sign-in paths take a group.");
                }

                form.PathRules.Add(new GatePathRule { Prefix = path.Prefix ?? string.Empty, Access = access ?? GatePathAccess.App, MinGroupId = ruleGroup });
            }
        }

    }

    /// <summary>The file, or why it can't be read.</summary>
    internal static (GateImportFile? File, string? Error) Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, "Paste or upload a gate rules file first.");
        }

        if (text.Length > MaxLength)
        {
            return (null, "The file is larger than 1 MB.");
        }

        GateImportFile? file;
        try
        {
            file = JsonSerializer.Deserialize<GateImportFile>(text, Json);
        }
        catch (JsonException e)
        {
            // The serializer's own message names .NET types; say where the problem is instead.
            return (null, e.Path is { Length: > 0 } path
                ? $"The file can't be read at {path} (line {(e.LineNumber ?? 0) + 1}): an unknown field, a typo, or a value of the wrong kind (text, number, true/false, list)."
                : "That isn't JSON. Check the brackets, quotes and commas.");
        }

        if (file?.Format is not (Format or Format1))
        {
            return (null, $"The file must say \"format\": \"{Format}\" (or \"{Format1}\").");
        }

        // A first-format file means what it meant then: anything newer needs the newer format, so it can't be a typo.
        if (file.Format == Format1 && (file.Apps ?? []).Select((app, i) => (app, i)).FirstOrDefault(entry =>
                entry.app is not null && (entry.app.NewerFields().Any() || ParseMode(entry.app.Mode) == GateMode.Open)) is { app: { } newer } found)
        {
            var what = ParseMode(newer.Mode) == GateMode.Open ? "mode \"open\"" : newer.NewerFields().First();
            return (null, $"apps[{found.i}] uses {what}, which needs \"format\": \"{Format}\".");
        }

        if (file.Format == Format1 && file.AppPort is not null)
        {
            return (null, $"appPort needs \"format\": \"{Format}\".");
        }

        if ((file.Apps?.Count ?? 0) > GateRules.MaxApps)
        {
            return (null, $"The file lists more than {GateRules.MaxApps} apps.");
        }

        return NullEntry(file) is { } where ? (null, $"{where} is null; leave out what you don't need instead.") : (file, null);
    }

    /// <summary>
    /// One app's fields in the import file's words, as <c>PATCH /api/v2/gate/apps/{id}</c> takes them (format 1.1), or
    /// why they can't be read.
    /// </summary>
    internal static (GateImportApp? App, string? Error) ReadApp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, "Send the fields to change as a JSON object.");
        }

        GateImportApp? app;
        try
        {
            app = JsonSerializer.Deserialize<GateImportApp>(text, Json);
        }
        catch (JsonException e)
        {
            return (null, e.Path is { Length: > 0 } path
                ? $"The body can't be read at {path}: an unknown field, a typo, or a value of the wrong kind (text, number, true/false, list)."
                : "That isn't JSON. Check the brackets, quotes and commas.");
        }

        if (app is null)
        {
            return (null, "Send the fields to change as a JSON object.");
        }

        return NullEntry(new GateImportFile { Format = Format, Apps = [app] }) is { } where
            ? (null, $"{where["apps[0].".Length..]} is null; leave out what you don't need instead.")
            : (app, null);
    }

    /// <summary>The first list entry that is JSON <c>null</c>, as a path such as <c>apps[2].paths[0]</c>, or null when there is none.</summary>
    private static string? NullEntry(GateImportFile file)
    {
        static int? FirstNull<T>(List<T>? list) => list?.FindIndex(item => item is null) is >= 0 and var index ? index : null;

        if (FirstNull(file.LanNetworks) is { } lan)
        {
            return $"lanNetworks[{lan}]";
        }

        if (FirstNull(file.Apps) is { } app)
        {
            return $"apps[{app}]";
        }

        foreach (var (item, i) in (file.Apps ?? []).Select((item, i) => (item, i)))
        {
            var where = (FirstNull(item.LanNetworks), FirstNull(item.SignInPaths), FirstNull(item.AllowUsers), FirstNull(item.Paths)) switch
            {
                ({ } n, _, _, _) => $"lanNetworks[{n}]",
                (_, { } n, _, _) => $"signInPaths[{n}]",
                (_, _, { } n, _) => $"allowUsers[{n}]",
                (_, _, _, { } n) => $"paths[{n}]",
                _ => (FirstNull(item.ExtraFrameAncestors), FirstNull(item.CookieAllowList), FirstNull(item.HeaderRules)) switch
                {
                    ({ } n, _, _) => $"extraFrameAncestors[{n}]",
                    (_, { } n, _) => $"cookieAllowList[{n}]",
                    (_, _, { } n) => $"headerRules[{n}]",
                    _ => null,
                },
            };
            if (where is not null)
            {
                return $"apps[{i}].{where}";
            }
        }

        return null;
    }

    internal static GateMode? ParseMode(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "gate" => GateMode.Gate,
        "lan" => GateMode.Lan,
        "lan-only" => GateMode.LanOnly,
        "paths" => GateMode.Paths,
        "open" => GateMode.Open,
        _ => null,
    };

    internal static GateFraming? ParseFraming(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "app-decides" => GateFraming.AppDecides,
        "allow-homeport" => GateFraming.AllowHomePort,
        "only-homeport" => GateFraming.OnlyHomePort,
        "app-or-homeport" => GateFraming.AppOrHomePort,
        _ => null,
    };

    internal static GateCookieForwarding? ParseForwardCookies(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "all" => GateCookieForwarding.All,
        "only-named" => GateCookieForwarding.OnlyNamed,
        _ => null,
    };

    /// <summary>
    /// A list from the file as the form's text, or null when the file leaves it out. One value per entry: an entry with a
    /// comma or a space would turn into more than one when the form splits the text, so it's a problem instead.
    /// </summary>
    private static string? JoinEntries(List<string>? entries, string field, List<string> problems)
    {
        if (entries is null)
        {
            return null;
        }

        if (entries.FirstOrDefault(entry => entry.Trim().Any(c => c == ',' || char.IsWhiteSpace(c))) is { } bad)
        {
            problems.Add($"{field}: one value per entry, not \"{bad}\".");
        }

        return string.Join(", ", entries);
    }

    internal static GatePathAccess? ParseAccess(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "public" => GatePathAccess.Public,
        "sign-in" => GatePathAccess.SignIn,
        "lan-only" => GatePathAccess.LanOnly,
        "app" => GatePathAccess.App,
        _ => null,
    };

    /// <summary>A group as a number (0 to 998), a group's name (ignoring case), or <c>"anyone signed in"</c> (998).</summary>
    internal static int? GroupId(JsonElement value, IEnumerable<(int Id, string Name)> groups) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.String when value.GetString()!.Trim().Equals("anyone signed in", StringComparison.OrdinalIgnoreCase) => GroupLevels.AnySignedIn,
        JsonValueKind.String => groups.Where(g => string.Equals(g.Name, value.GetString()!.Trim(), StringComparison.OrdinalIgnoreCase)).Select(g => (int?)g.Id).FirstOrDefault(),
        _ => null,
    };

    /// <summary>
    /// A new app in words: its mode, upstream and who gets in, as the gate will decide it (GateSummary): "LAN only (no
    /// sign-in, refuse others) · http://192.168.0.20:8191/ · On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere:
    /// refused, even signed in". The app's group only shows where the gate asks for it.
    /// </summary>
    private static string Summary(GatedApp app, GateNames names, IReadOnlyList<System.Net.IPNetwork> gateLan) =>
        $"{GateSummary.ModeLabel(app.Mode)} · {app.BackendUrl} · {GateSummary.For(app, gateLan, names).Text}";

    /// <summary>
    /// Whether a change to <paramref name="app"/> (its changed field names, as <see cref="GateAdmin.StageAppAsync"/> lists
    /// them) may let more people reach something: who gets in, where the app points (an open app pointed at another
    /// service publishes that one; so does another host name, or the host sent to an upstream that routes by it), or the
    /// app turned back on.
    /// </summary>
    internal static bool TouchesAccess(IEnumerable<string> changed, GatedApp app) => changed.Select(field => field.Split(' ')[0]).Any(field =>
        AccessFields.Contains(field) ||
        field is nameof(GatedApp.BackendUrl) or nameof(GatedApp.AllowLocalBackend) or nameof(GatedApp.Host) or nameof(GatedApp.PreserveHost) ||
        (field == nameof(GatedApp.Enabled) && app.Enabled));

    /// <summary>
    /// The change starts telling the app who's signed in: High risk, as it widens what the app trusts (anyone who reaches
    /// the app some other way could send the same headers).
    /// </summary>
    internal static bool TurnsOnIdentityHeaders(IEnumerable<string> changed, GatedApp app) =>
        app.SendIdentityHeaders && changed.Any(field => field.Split(' ')[0] == nameof(GatedApp.SendIdentityHeaders));

    /// <summary>
    /// The change touches header rules: High risk either way, since a header to the app can be what it trusts (an API key,
    /// say) and one to the browser can be what protects it.
    /// </summary>
    internal static bool ChangesHeaders(IEnumerable<string> changed) => changed.Contains(nameof(GatedApp.HeaderRules));

    /// <summary>Why a file or a plan can't carry a secret's text.</summary>
    internal const string NoPlainSecret =
        "leave the secret's value out. Files get shared and plans are kept and shown, so type it on Admin > Gate or send it with PATCH /gate/apps/{id}.";

    // The fields that change who gets in; an update that touches any of them says who gets in now.
    private static readonly HashSet<string> AccessFields =
    [
        nameof(GatedApp.Mode), nameof(GatedApp.MinGroupId), nameof(GatedApp.AllowedUserIds), nameof(GatedApp.AllowedGroupIds),
        nameof(GatedApp.LanCidrs), nameof(GatedApp.PathPrefixes), nameof(GatedApp.PathRules),
    ];

    /// <summary>
    /// What an update changes, in words with the new values: "upstream: http://…, mode: Everyone signs in, who gets in now:
    /// On your LAN (…): anyone, no sign-in · Elsewhere: Admin → User, signed in".
    /// </summary>
    internal static string Changes(List<string> changed, GatedApp app, GateNames names, IReadOnlyList<System.Net.IPNetwork> gateLan)
    {
        var fields = changed.Select(field => field.Split(' ')[0]).ToList();
        var words = fields.Select(field => field switch
        {
            nameof(GatedApp.Mode) => $"mode: {GateSummary.ModeLabel(app.Mode)}",
            // The group and allow lists only matter where the gate asks for a sign-in: the summary below says where.
            nameof(GatedApp.MinGroupId) or nameof(GatedApp.AllowedUserIds) or nameof(GatedApp.AllowedGroupIds) => null,
            nameof(GatedApp.BackendUrl) => $"upstream: {app.BackendUrl}",
            nameof(GatedApp.LanCidrs) => $"LAN networks: {(app.LanCidrs.Count == 0 ? "the gate's" : string.Join(", ", app.LanCidrs))}",
            nameof(GatedApp.PathPrefixes) => $"sign-in paths: {(app.PathPrefixes.Count == 0 ? "none" : string.Join(", ", app.PathPrefixes))}",
            nameof(GatedApp.PathRules) => app.PathRules.Count == 0 ? "no path rules" : HumanText.Count(app.PathRules.Count, "path rule"),
            nameof(GatedApp.HeaderRules) => app.HeaderRules.Count == 0 ? "no header rules" : $"header rules: {string.Join("; ", app.HeaderRules.Select(GateHeaderRules.Describe))}",
            nameof(GatedApp.PreserveHost) => app.PreserveHost ? "sends the public host name" : "sends the backend's host name",
            nameof(GatedApp.AcceptAnyCertificate) => app.AcceptAnyCertificate ? "accepts any certificate" : "checks the certificate",
            nameof(GatedApp.AllowLocalBackend) => app.AllowLocalBackend ? "local backend allowed" : "no local backend",
            nameof(GatedApp.Enabled) => app.Enabled ? "turned on" : "turned off",
            nameof(GatedApp.HostOnlyCookie) => app.HostOnlyCookie ? "host-only cookie" : "shared portal session",
            nameof(GatedApp.Framing) => $"showing inside HomePort: {FramingName(app.Framing)}",
            nameof(GatedApp.ExtraFrameAncestors) => $"other sites allowed to embed it: {(app.ExtraFrameAncestors.Count == 0 ? "none" : string.Join(", ", app.ExtraFrameAncestors))}",
            nameof(GatedApp.FixHttpRedirects) => app.FixHttpRedirects ? "fixes http:// redirects" : "leaves http:// redirects",
            nameof(GatedApp.ShowOnStartPage) => app.ShowOnStartPage ? "shown on the start page" : "not on the start page",
            nameof(GatedApp.SendIdentityHeaders) => app.SendIdentityHeaders ? "tells the app who's signed in" : "doesn't tell the app who's signed in",
            nameof(GatedApp.InjectBar) => app.InjectBar ? "HomePort bar on" : "HomePort bar off",
            nameof(GatedApp.ForwardCookies) => app.ForwardCookies == GateCookieForwarding.OnlyNamed ? "only the named cookies reach the app" : "all cookies reach the app",
            nameof(GatedApp.CookieAllowList) => $"cookie names: {(app.CookieAllowList.Count == 0 ? "none" : string.Join(", ", app.CookieAllowList))}",
            nameof(GatedApp.ActivityTimeoutSeconds) => string.Create(CultureInfo.InvariantCulture, $"idle timeout: {app.ActivityTimeoutSeconds} s"),
            nameof(GatedApp.ConnectTimeoutSeconds) => app.ConnectTimeoutSeconds is { } seconds
                ? string.Create(CultureInfo.InvariantCulture, $"connect timeout: {seconds} s")
                : "connect timeout: the default",
            nameof(GatedApp.OwnerRef) => $"owner's id: {app.OwnerRef ?? "none"}",
            nameof(GatedApp.MaxRequestBodyMegabytes) => app.MaxRequestBodyMegabytes is { } megabytes
                ? string.Create(CultureInfo.InvariantCulture, $"upload limit: {megabytes} MB")
                : "no upload limit",
            var other => other,
        }).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (fields.Any(AccessFields.Contains))
        {
            words.Add($"who gets in now: {GateSummary.For(app, gateLan, names).Text}");
        }

        return string.Join(", ", words);
    }
    /// <summary>Framing as the import file writes it.</summary>
    public static string FramingName(GateFraming framing) => framing switch
    {
        GateFraming.AllowHomePort => "allow-homeport",
        GateFraming.OnlyHomePort => "only-homeport",
        GateFraming.AppOrHomePort => "app-or-homeport",
        _ => "app-decides",
    };

    /// <summary>The mode as the import file writes it.</summary>
    public static string ModeName(GateMode mode) => mode == GateMode.LanOnly ? "lan-only" : mode.ToString().ToLowerInvariant();

    private static (GateImportPlan, AdminError?) Failed(List<GateImportChange> changes, string? lanChange, List<string> errors) =>
        (new GateImportPlan(changes, lanChange, errors),
         new AdminError(StatusCodes.Status422UnprocessableEntity, errors.Count == 1 ? errors[0] : $"{errors.Count} problems; nothing was imported. See the preview."));
}
