using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// <c>/api/admin/v1/gate</c> (docs/gate.md "Automating the gate"): the gate's apps with their health, one app's change,
/// the gate-wide settings and the import, with the same checks, audit entries and reload as Admin > Gate. Reads need
/// <c>gate:read</c>, changes <c>gate:write</c> (Admins only for sessions). Changing who gets in (a new app, a mode, a
/// group, allow lists, LAN networks, path rules, the upstream, turning an app back on, the gate's settings) is High risk
/// and needs <c>admin:high</c> from a token. A token limited to one owner only changes that owner's apps. Path-mode apps are read-only here: they share
/// HomePort's origin, so only an Admin signed in to HomePort changes them.
/// </summary>
internal static class GateApiEndpoints
{
    /// <summary>The largest PATCH or PUT body.</summary>
    public const int MaxBodyLength = 64_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    internal sealed record GatePathView(string Prefix, string Access, int? Group);

    /// <summary>A header rule in the import file's words; a stored secret's value is always <c>***Secure***</c>.</summary>
    internal sealed record GateHeaderView(string On, string Action, string Name, string? Value, bool Secret);

    internal sealed record GateHealthView(string Status, int? StatusCode, string? Problem, DateTimeOffset? Checked, bool Served);

    /// <summary>
    /// An app with every setting in the import file's words (so it can be sent back), who gets in, its health and its
    /// owner. The ETag covers everything but <see cref="Health"/>.
    /// </summary>
    internal sealed record GateAppView(
        int Id, string Host, string? PathPrefix, int? TabId, string Owner, string? OwnerRef, string Upstream, string Mode, int Group,
        IReadOnlyList<string> AllowUsers, IReadOnlyList<int> AllowGroups, IReadOnlyList<string> LanNetworks, IReadOnlyList<string> SignInPaths,
        IReadOnlyList<GatePathView> Paths, bool AcceptAnyCertificate, bool AllowLocalBackend, bool PreserveHost, bool PassPortalCookies,
        bool HostOnlyCookie, string Framing, IReadOnlyList<string> ExtraFrameAncestors, bool FixHttpRedirects, bool IdentityHeaders, bool InjectBar, string BarStyle,
        string ForwardCookies, IReadOnlyList<string> CookieAllowList, int ActivityTimeoutSeconds, int? ConnectTimeoutSeconds,
        int? MaxRequestBodyMegabytes, bool SameOriginConfirmed, bool Enabled, bool Maintenance, string? MaintenanceMessage, IReadOnlyList<GateHeaderView> HeaderRules, bool ShowOnStartPage, string WhoGetsIn,
        GateHealthView? Health)
    {
        /// <summary>The secrets' keys, never shown: a new value gets a new key, so replacing a secret changes the ETag too.</summary>
        [JsonIgnore]
        public string? SecretKeys { get; init; }

        [JsonIgnore]
        public string ETag => SecretKeys is { Length: > 0 } keys ? ETags.For(new { App = this with { Health = null }, keys }) : ETags.For(this with { Health = null });
    }

    internal sealed record GateAppList(IReadOnlyList<GateAppView> Items);

    internal sealed record GateAppChange(string Message, GateAppView App);

    internal sealed record GateHealthEntry(int Id, string Host, string? PathPrefix, bool Enabled, bool Maintenance, GateHealthView Health);

    internal sealed record GateHealthList(bool GateOn, IReadOnlyList<GateHealthEntry> Items);

    /// <summary>The gate-wide settings; those from <c>HomePort__</c> environment variables are read-only here.</summary>
    internal sealed record GateSettingsView(
        bool ProxyEnabled, bool Active, IReadOnlyList<string> LanNetworks, string? AppDomain, string? PortalHost, IReadOnlyList<string> AdditionalHosts,
        string UnknownHosts, bool AccessLog);

    /// <summary>The body of <c>PUT /gate/settings</c>; a field left out stays as it is.</summary>
    internal sealed class SettingsBody
    {
        public bool? ProxyEnabled { get; set; }
        public List<string>? LanNetworks { get; set; }
    }

    internal sealed record ImportChangeView(string Host, string Action, string Details, bool ChangesAccess);

    internal sealed record ImportResult(bool Preview, bool Applied, bool HighRisk, IReadOnlyList<ImportChangeView> Changes, string? LanChange, IReadOnlyList<string> Errors);

    public static void MapGateAdminApi(this RouteGroupBuilder api)
    {
        var gate = api.MapGroup("/gate").WithTags("Gate");

        gate.MapGet("/apps", ListAsync)
            .RequireAdminApi(AgentScopes.GateRead, GroupLevels.Admin)
            .WithName("gate.apps.list")
            .WithSummary("Every gated app with its settings, who gets in, its health and its owner")
            .Produces<GateAppList>();

        gate.MapGet("/apps/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.GateRead, GroupLevels.Admin)
            .WithName("gate.apps.get")
            .WithSummary("One gated app, with its ETag")
            .Produces<GateAppView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        gate.MapPatch("/apps/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.GateWrite, GroupLevels.Admin, ownItems: true)
            .WithName("gate.apps.update")
            .WithSummary("Change the fields the body gives, in the import file's words. Changing who gets in needs admin:high")
            .Accepts<GateImportApp>("application/json")
            .Produces<GateAppChange>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        gate.MapDelete("/apps/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.GateWrite, GroupLevels.Admin, ownItems: true)
            .WithName("gate.apps.delete")
            .WithSummary("Delete a gated app. One made for a tab gives the tab its own address back, in a new window")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        gate.MapGet("/health", HealthAsync)
            .RequireAdminApi(AgentScopes.GateRead, GroupLevels.Admin)
            .WithName("gate.health")
            .WithSummary("Each app's backend: up, down or unknown, with the status code it answered")
            .Produces<GateHealthList>();

        gate.MapGet("/settings", GetSettingsAsync)
            .RequireAdminApi(AgentScopes.GateRead, GroupLevels.Admin)
            .WithName("gate.settings.get")
            .WithSummary("The gate-wide settings, with their ETag")
            .Produces<GateSettingsView>();

        gate.MapPut("/settings", PutSettingsAsync)
            .RequireAdminApi(AgentScopes.GateWrite, GroupLevels.Admin, AdminRisk.High)
            .WithName("gate.settings.update")
            .WithSummary("Turn the gate on or off and set its LAN networks")
            .Accepts<SettingsBody>("application/json")
            .Produces<GateSettingsView>()
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        gate.MapPost("/import", ImportAsync)
            .RequireAdminApi(AgentScopes.GateWrite, GroupLevels.Admin, ownItems: true)
            .AddEndpointFilter(LimitImportBodyAsync)
            .WithIdempotency()
            .WithName("gate.import")
            .WithSummary("Import gate rules (homeport-gate/1 or /1.1). ?preview=true (the default) changes nothing; ?preview=false applies")
            .Produces<ImportResult>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>The most an import body may be in bytes: a 1 MB file of text, at up to 4 bytes a character.</summary>
    public const long MaxImportBytes = 4L * GateImport.MaxLength;

    /// <summary>
    /// Caps the import's body before anything reads it (the idempotency key's hash reads it whole): a <c>413</c> at once
    /// when the length says so, else when Kestrel stops reading at the cap.
    /// </summary>
    private static async ValueTask<object?> LimitImportBodyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.ContentLength > MaxImportBytes)
        {
            return TooLarge();
        }

        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxImportBytes;
        }

        try
        {
            return await next(context);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TooLarge();
        }

        static IResult TooLarge() => AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The file is larger than 1 MB.");
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var apps = await call.Db.GatedApps.AsNoTracking().OrderBy(a => a.Id).ToListAsync(cancellationToken);
        var context = await ContextAsync(call, cancellationToken);
        return TypedResults.Ok(new GateAppList([.. apps.Select(app => View(app, context))]));
    }

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } app)
        {
            return NotFound();
        }

        var view = View(app, await ContextAsync(call, cancellationToken));
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        if (await ReadTextAsync(request, MaxBodyLength, cancellationToken) is not { } text)
        {
            return AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The body is larger than 64,000 characters.");
        }

        (text, var code, var password) = TakeProof(call, text);
        var (patch, readError) = GateImport.ReadApp(text);
        if (patch is null)
        {
            return Invalid(readError!);
        }

        if (patch.Upstream is not null || patch.Host is not null || patch.IdentityHeaders == true || patch.AcceptAnyCertificate == true ||
            patch.ForwardCookies is not null || patch.CookieAllowList is not null || patch.HeaderRules is not null ||
            patch.Mode is not null || patch.LanNetworks is not null || patch.SignInPaths is not null || patch.Paths is not null || patch.Enabled is not null)
        {
            call = await SignInProof.ForCallAsync(call, request.HttpContext, [ConfirmGroup.Addresses, ConfirmGroup.AppAccess], code, password, "changing where an app leads, what it gets or who opens it");
        }

        var db = call.Db;
        AppEdit? edit = null;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            edit = await UpdateAppAsync(call, id, patch, ifMatch, cancellationToken);
            return edit.Error;
        }, cancellationToken);
        var (outcome, problems) = (edit?.Outcome, edit?.Problems);
        if (error is not null)
        {
            return problems is { Count: > 0 }
                ? AdminProblem.Result(error.Status, "validation", error.Message, new Dictionary<string, string[]> { ["body"] = [.. problems.Select(Sentence)] })
                : error.ToProblem();
        }

        if (outcome != "No change")
        {
            await ReloadAsync(call);
        }

        db.ChangeTracker.Clear();
        var saved = View(await db.GatedApps.AsNoTracking().FirstAsync(a => a.Id == id, cancellationToken), await ContextAsync(call, cancellationToken));
        return ETags.With(TypedResults.Ok(new GateAppChange(outcome!, saved)), saved.ETag);
    }

    /// <summary>
    /// Takes <c>code</c> and <c>currentPassword</c> out of a person's body: they confirm it's them
    /// (<see cref="SignInProof.ForCallAsync"/>) and are never fields of an app or a file.
    /// </summary>
    private static (string Text, string? Code, string? Password) TakeProof(AdminCall call, string text)
    {
        if (call.IsToken || !(text.Contains("\"code\"", StringComparison.Ordinal) || text.Contains("\"currentPassword\"", StringComparison.Ordinal)))
        {
            return (text, null, null);
        }

        try
        {
            if (JsonNode.Parse(text, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) is not JsonObject body)
            {
                return (text, null, null);
            }

            var (code, password) = (Take(body, "code"), Take(body, "currentPassword"));
            return (body.ToJsonString(), code, password);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // Whoever reads it next says what's wrong with it.
            return (text, null, null);
        }

        static string? Take(JsonObject body, string name)
        {
            var value = body[name] is JsonValue given && given.TryGetValue<string>(out var typed) ? typed : null;
            body.Remove(name);
            return value;
        }
    }

    /// <summary>What <see cref="UpdateAppAsync"/> did: its words for the change ("No change" for none), or why not.</summary>
    internal sealed record AppEdit(string? Outcome, List<string>? Problems, AdminError? Error);

    /// <summary>
    /// Changes app <paramref name="id"/> as <c>PATCH /gate/apps/{id}</c> and a plan's <c>gate.app.update</c> step do,
    /// inside the caller's transaction. The caller reloads the gate after the commit unless nothing changed.
    /// </summary>
    internal static async Task<AppEdit> UpdateAppAsync(AdminCall call, int id, GateImportApp patch, string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var options = call.Services.GetRequiredService<HomePortOptions>();
        if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } existing)
        {
            return new(null, null, new AdminError(StatusCodes.Status404NotFound, "There's no gated app with that id.", Code: "gate.app-not-found"));
        }

        var context = await ContextAsync(call, cancellationToken);
        if (ETags.Mismatch(View(existing, context).ETag, ifMatch) is { } changedSince)
        {
            return new(null, null, changedSince);
        }

        if ((call.MayChange(existing.Owner) ?? (patch.OwnerRefSent ? call.MaySetOwnerRef(patch.OwnerRef) : null)) is { } notYours)
        {
            return new(null, null, notYours);
        }

        if (existing.PathPrefix is not null)
        {
            return new(null, null, new AdminError(StatusCodes.Status403Forbidden,
                "This is a path-mode app: it shares HomePort's origin, so only an Admin signed in to HomePort changes it, in the tab editor.", Code: "gate.path-mode"));
        }

        if (existing.TabId is not null && (patch.Host is not null || patch.Group is not null))
        {
            return new(null, null, Problem("This app follows its tab: change its host and group in the tab editor."));
        }

        if (patch.HeaderRules?.FirstOrDefault(rule => rule.HasPlainSecret) is { } secretRule)
        {
            // HighRiskNotes is only set while a plan is made, previewed or applied.
            if (call.HighRiskNotes is not null)
            {
                return new(null, null, Problem($"{secretRule.Name}: {GateImport.NoPlainSecret}"));
            }

            if (!call.Allows(AgentScopes.SecretsWrite))
            {
                return new(null, null, new AdminError(StatusCodes.Status403Forbidden,
                    "Setting a secret header value needs a token with secrets:write, or an Admin on the gate page.", Code: "auth.scope"));
            }
        }

        var users = context.Names.Users.Select(pair => (pair.Key, pair.Value)).ToList();
        var form = GateAdmin.ToForm(existing, context.Names.Users.Keys.ToHashSet(), context.Names.Groups.Select(g => g.Id).ToHashSet());
        form.Host = patch.Host ?? form.Host;
        var problems = new List<string>();
        GateImport.ApplyFields(patch, form, users, context.Names.Groups, problems);
        if (problems.Count > 0)
        {
            return new(null, problems, Problem("Some fields can't be read; see errors."));
        }

        var (app, changed, stageError) = await GateAdmin.StageAppAsync(db, call.Time, options, form);
        if (stageError is not null)
        {
            return new(null, null, stageError);
        }

        GateImport.SetOwnerRef(patch, app!, changed);

        if (changed is not { Count: > 0 })
        {
            return new("No change", null, null);
        }

        if (await TurnedOffRiskAsync(call, existing, app!, cancellationToken) is { } undocks)
        {
            return new(null, null, undocks);
        }

        var pastOwn = await PastOwnAsync(call, existing, app!, cancellationToken);

        if (GateImport.TouchesAccess(changed, app!) && AppRisk(call, pastOwn, "Changing who gets into an app") is { } high)
        {
            return new(null, null, high);
        }

        if (GateImport.TurnsOnIdentityHeaders(changed, app!) && AppRisk(call, pastOwn, IdentityHeadersRisk) is { } trusted)
        {
            return new(null, null, trusted);
        }

        if (GateImport.ChangesHeaders(changed) && AppRisk(call, pastOwn, HeaderRulesRisk) is { } headers)
        {
            return new(null, null, headers);
        }

        var opening = GateAdmin.Opening(db, app!);
        if (await GateAdmin.ConfirmAsync(db, app!, (group, token) => call.ConfirmAsync(group, token), cancellationToken, call.LoosenedNotes) is { } unconfirmed)
        {
            return new(null, null, unconfirmed);
        }

        await db.SaveChangesAsync(cancellationToken);
        await GateHeaderRules.SaveSecretsAsync(call.Services.GetRequiredService<SecretStore>(), form.NewHeaderSecrets, cancellationToken);
        AdminAudit.Add(call, "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
        foreach (var (action, detail) in opening?.Entries ?? [])
        {
            AdminAudit.Add(call, action, detail(app));
        }

        await db.SaveChangesAsync(cancellationToken);
        return new("Updated: " + GateImport.Changes(changed, app, context.Names, context.GateLan), null, null);
    }

    private static async Task<IResult> DeleteAsync(AdminCall call, int id, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var error = await AdminWrite.RunAsync(call, () => DeleteAppAsync(call, id, ifMatch, cancellationToken), cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        await ReloadAsync(call);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Deletes app <paramref name="id"/> as <c>DELETE /gate/apps/{id}</c> and a plan's <c>gate.app.delete</c> step do, inside
    /// the caller's transaction, through the gate page's own delete (<see cref="GateAdmin.DeleteAppAsync"/>). The caller
    /// reloads the gate after the commit. An app made for a tab changes that tab too, so the call must be allowed both.
    /// </summary>
    internal static async Task<AdminError?> DeleteAppAsync(AdminCall call, int id, string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } app)
        {
            return new AdminError(StatusCodes.Status404NotFound, "There's no gated app with that id.", Code: "gate.app-not-found");
        }

        if (ETags.Mismatch(View(app, await ContextAsync(call, cancellationToken)).ETag, ifMatch) is { } changedSince)
        {
            return changedSince;
        }

        if (call.MayChange(app.Owner) is { } notYours)
        {
            return notYours;
        }

        if (app.PathPrefix is not null)
        {
            return new AdminError(StatusCodes.Status403Forbidden,
                "This is a path-mode app: it shares HomePort's origin, so only an Admin signed in to HomePort changes it, in the tab editor.", Code: "gate.path-mode");
        }

        if (app.TabId is { } tabId && await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tabId, cancellationToken) is { } tab &&
            AppAddresses.PointsAt(tab.Url, app) && call.MayChange(tab.Owner) is { } tabNotYours)
        {
            return tabNotYours;
        }

        return await GateAdmin.DeleteAppAsync(db, call.Caller, call.Time, id, call);
    }

    private static async Task<IResult> HealthAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var apps = await call.Db.GatedApps.AsNoTracking().OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.Host, a.PathPrefix, a.Enabled, a.Maintenance }).ToListAsync(cancellationToken);
        var health = call.Services.GetRequiredService<GateHealth>();
        var config = call.Services.GetRequiredService<GateConfig>();
        return TypedResults.Ok(new GateHealthList(config.Enabled,
            [.. apps.Select(app => new GateHealthEntry(app.Id, app.Host, app.PathPrefix, app.Enabled, app.Maintenance, HealthView(app.Id, health, config)))]));
    }

    private static async Task<IResult> GetSettingsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var view = await SettingsViewAsync(call, cancellationToken);
        return ETags.With(TypedResults.Ok(view), ETags.For(view));
    }

    private static async Task<IResult> PutSettingsAsync(
        AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        if (await ReadTextAsync(request, MaxBodyLength, cancellationToken) is not { } text)
        {
            return AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The body is larger than 64,000 characters.");
        }

        (text, var code, var password) = TakeProof(call, text);
        SettingsBody? body;
        try
        {
            body = string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<SettingsBody>(text, Json);
        }
        catch (JsonException)
        {
            body = null;
        }

        if (body is null || body.LanNetworks?.Any(network => network is null) == true)
        {
            return Invalid("Send a JSON object with proxyEnabled (true or false) and/or lanNetworks (a list of networks); nothing else.");
        }

        if (body.LanNetworks?.Any(network => network.Trim().Any(c => c == ',' || char.IsWhiteSpace(c))) == true)
        {
            return Invalid("lanNetworks takes one network per entry.");
        }

        call = await SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.Addresses, code, password, "adding a LAN network");
        var options = call.Services.GetRequiredService<HomePortOptions>();
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (ETags.Mismatch(ETags.For(await SettingsViewAsync(call, cancellationToken)), ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var gate = await new SettingsStore(call.Db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
            return await GateAdmin.SaveSettingsAsync(call.Db, call.Caller, call.Time, options, body.ProxyEnabled ?? gate.ProxyEnabled,
                string.Join(", ", body.LanNetworks ?? gate.LanNetworks), token => call.ConfirmAsync(ConfirmGroup.Addresses, token), call);
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        await ReloadAsync(call);
        var view = await SettingsViewAsync(call, cancellationToken);
        return ETags.With(TypedResults.Ok(view), ETags.For(view));
    }

    private static async Task<IResult> ImportAsync(AdminCall call, HttpRequest request, bool? preview, CancellationToken cancellationToken)
    {
        var previewOnly = preview ?? true;
        if (await ReadTextAsync(request, GateImport.MaxLength, cancellationToken) is not { } text)
        {
            return AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The file is larger than 1 MB.");
        }

        (text, var code, var password) = TakeProof(call, text);
        if (!previewOnly)
        {
            call = await SignInProof.ForCallAsync(call, request.HttpContext, [ConfirmGroup.Addresses, ConfirmGroup.AppAccess], code, password, "importing gate rules");
        }

        var db = call.Db;
        var options = call.Services.GetRequiredService<HomePortOptions>();
        GateImportPlan plan;
        AdminError? error = null;
        if (previewOnly)
        {
            (plan, error) = await GateImport.PreviewAsync(db, call.Caller, call.Time, options, text, call);
        }
        else
        {
            GateImportPlan? applied = null;
            error = await AdminWrite.RunAsync(call, async () =>
            {
                (applied, var importError) = await ImportFileAsync(call, text, (plan, saved) => ImportRiskAsync(call, plan, saved, cancellationToken), cancellationToken);
                return importError;
            }, cancellationToken);
            db.ChangeTracker.Clear();
            if (applied is null)
            {
                return error!.ToProblem();
            }

            plan = applied;
            if (error is null)
            {
                await ReloadAsync(call);
            }
        }

        var result = new ImportResult(previewOnly, !previewOnly && error is null, IsHighRisk(plan),
            [.. plan.Changes.Select(change => new ImportChangeView(change.Host, change.Action, change.Details, change.ChangesAccess))], plan.LanChange, plan.Errors);
        if (error is not null && plan.Errors.Count == 0)
        {
            return error.ToProblem();
        }

        if (plan.Errors.Count > 0)
        {
            var refusal = error ?? new AdminError(StatusCodes.Status422UnprocessableEntity, plan.Errors.Count == 1 ? plan.Errors[0] : $"{plan.Errors.Count} problems; nothing was imported.");
            return AdminProblem.Result(refusal.Status, refusal.Code ?? AdminProblem.CodeFor(refusal.Status), refusal.Message,
                extra: new Dictionary<string, object?> { ["errors"] = plan.Errors, ["changes"] = result.Changes });
        }

        return TypedResults.Ok(result);
    }

    /// <summary>What <see cref="View"/> needs besides the app: names for the summary, the gate's LAN, health and the running gate.</summary>
    internal sealed record ViewContext(GateNames Names, IReadOnlyList<System.Net.IPNetwork> GateLan, GateHealth Health, GateConfig Config);

    internal static GateAppView View(GatedApp app, ViewContext context) => new(
        app.Id,
        app.Host,
        app.PathPrefix,
        app.TabId,
        ItemOwners.Name(app.Owner),
        app.OwnerRef,
        app.BackendUrl,
        GateImport.ModeName(app.Mode),
        app.MinGroupId,
        [.. app.AllowedUserIds.Select(id => context.Names.Users.GetValueOrDefault(id)).OfType<string>()],
        app.AllowedGroupIds,
        app.LanCidrs,
        app.PathPrefixes,
        [.. app.PathRules.Select(rule => new GatePathView(rule.Prefix, AccessName(rule.Access), rule.MinGroupId))],
        app.AcceptAnyCertificate,
        app.AllowLocalBackend,
        app.PreserveHost,
        app.PassPortalCookies,
        app.HostOnlyCookie,
        GateImport.FramingName(app.Framing),
        app.ExtraFrameAncestors,
        app.FixHttpRedirects,
        app.SendIdentityHeaders,
        app.InjectBar,
        app.BarStyle == GateBarStyle.TopBar ? "top-bar" : "pill",
        app.ForwardCookies == GateCookieForwarding.OnlyNamed ? "only-named" : "all",
        app.CookieAllowList,
        GateRules.IsActivityTimeout(app.ActivityTimeoutSeconds) ? app.ActivityTimeoutSeconds : GateRules.DefaultActivityTimeoutSeconds,
        app.ConnectTimeoutSeconds,
        app.MaxRequestBodyMegabytes,
        app.SameOriginConfirmed,
        app.Enabled,
        app.Maintenance,
        app.MaintenanceMessage,
        [.. GateHeaderRules.ForForm(app.HeaderRules).Select(rule => new GateHeaderView(GateHeaderRules.DirectionName(rule.Direction), GateHeaderRules.ActionName(rule.Action), rule.Name, rule.Value, rule.Secret))],
        app.ShowOnStartPage,
        GateSummary.For(app, context.GateLan, context.Names).Text,
        HealthView(app.Id, context.Health, context.Config))
    {
        SecretKeys = string.Join(',', app.HeaderRules.Select(rule => rule.SecretKey).OfType<string>()),
    };

    private static GateHealthView HealthView(int id, GateHealth health, GateConfig config)
    {
        var status = health.Status(id);
        return new GateHealthView(status is null ? "unknown" : status.Up ? "up" : "down", status?.StatusCode, status?.Problem, status?.Checked, config.Find(id) is not null && config.Refusal(id) is null);
    }

    private static async Task<GateSettingsView> SettingsViewAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var gate = await new SettingsStore(call.Db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var options = call.Services.GetRequiredService<HomePortOptions>();
        var config = call.Services.GetRequiredService<GateConfig>();
        return new GateSettingsView(gate.ProxyEnabled, config.Enabled, gate.LanNetworks, gate.AppDomain, config.PortalHost, [.. options.AdditionalHosts],
            options.UnknownHosts switch
            {
                UnknownHostAnswer.Redirect => "redirect",
                UnknownHostAnswer.Allow => "allow",
                _ => "not-found",
            },
            options.GateAccessLog);
    }

    private static string AccessName(GatePathAccess access) => access switch
    {
        GatePathAccess.Public => "public",
        GatePathAccess.SignIn => "sign-in",
        GatePathAccess.LanOnly => "lan-only",
        _ => "app",
    };

    internal static async Task<ViewContext> ContextAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username }).ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken);
        var settings = await new SettingsStore(db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return new ViewContext(
            new GateNames([.. groups.Select(g => (g.Id, g.Name))], users),
            GateRules.ParseNetworks(settings.LanNetworks?.OfType<string>() ?? []).Networks,
            call.Services.GetRequiredService<GateHealth>(),
            call.Services.GetRequiredService<GateConfig>());
    }

    /// <summary>Refused for a token without <c>admin:high</c>; people (sessions) decide by their level, as on the gate page. A plan notes it.</summary>
    internal static AdminError? HighRisk(AdminCall call, string what) =>
        call.HighRisk(what, Refusal(what));

    /// <summary>
    /// <see cref="HighRisk"/> for the call's own app, which a trusted token may change without approval unless the change
    /// reaches past its own items (<paramref name="pastOwn"/>, from <see cref="PastOwnAsync"/>).
    /// </summary>
    private static AdminError? AppRisk(AdminCall call, bool pastOwn, string what) =>
        pastOwn ? HighRisk(call, what) : call.HighRiskOnOwnItem(what, Refusal(what));

    /// <summary>
    /// Taking away the app on the gate of a docked tab undocks it, which trust doesn't cover. For one that has to pair again only an
    /// Admin decides, as for the tab itself.
    /// </summary>
    internal static AdminError? DockRisk(AdminCall call, Dock.DockState state, string what) =>
        Dock.DockApps.IsForAdmin(state) || (call.OnlyTrusted && state == Dock.DockState.Docked) ? HighRisk(call, what) : null;

    /// <summary><see cref="DockRisk"/> for turning <paramref name="saved"/> off.</summary>
    private static async Task<AdminError?> TurnedOffRiskAsync(AdminCall call, GatedApp saved, GatedApp app, CancellationToken cancellationToken) =>
        !saved.Enabled || app.Enabled ? null
            : DockRisk(call, await Dock.DockApps.StateBehindAsync(call.Db, new SettingsStore(call.Db, call.Time), saved, cancellationToken),
                "Turning off the app on the gate of a tab with a Dock pairing");

    /// <summary>
    /// For a trusted token: whether changing an app reaches past its own items, so it needs approval after all. The saved
    /// or new app gets HomePort's cookie or uses a local backend, its host has more behind it (the forward-auth list,
    /// Jellyfin sign-on, a Dock pairing), or it takes a host it may not claim.
    /// </summary>
    private static async Task<bool> PastOwnAsync(AdminCall call, GatedApp? saved, GatedApp app, CancellationToken cancellationToken)
    {
        if (call.Trust is null)
        {
            return false;
        }

        GatedApp[] states = saved is null ? [app] : [saved, app];
        if (states.Any(state => state.PassPortalCookies || state.AllowLocalBackend) ||
            saved?.Host != app.Host && !await MayClaimAsync(call, app.Host, cancellationToken))
        {
            return true;
        }

        var store = new SettingsStore(call.Db, call.Time);
        var gate = await store.GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var (jellyfin, _, _) = await Sso.Jellyfin.JellyfinHandoff.HostAsync(store, cancellationToken);
        var docks = await Dock.DockApps.LoadAsync(call.Db, store, cancellationToken);
        var allTabs = await call.Db.Tabs.AsNoTracking().ToListAsync(cancellationToken);
        // Any of them may be docked, or this one was and has to pair again.
        if (docks.Damaged || (saved is not null && allTabs.Exists(tab => AppAddresses.Serves(saved, tab) && Dock.DockApps.IsForAdmin(docks.StateOf(tab)))))
        {
            return true;
        }

        var docked = docks.Apps.Values
            .Select(dock => Uri.TryCreate(dock.Origin, UriKind.Absolute, out var origin) ? GateSettings.NormalizeHostName(origin.HostName()) : null)
            .ToHashSet();
        docked.UnionWith(allTabs.Where(tab => Dock.DockApps.IsForAdmin(docks.StateOf(tab)))
            .Select(tab => Uri.TryCreate(tab.Url?.Trim(), UriKind.Absolute, out var address) ? GateSettings.NormalizeHostName(address.HostName()) : null));
        // A tab whose address has variables could send a viewer's values ({komga} is a session cookie) to this app.
        var templates = allTabs
            .SelectMany(tab => new[] { tab.Url, tab.LocalUrl })
            .Where(url => url?.Contains('{', StringComparison.Ordinal) == true)
            .ToList();
        return states.Select(state => state.Host).Any(host =>
            host == jellyfin || docked.Contains(host) || (gate.Hosts ?? []).Any(pattern => ReturnUrls.HostMatches(host, pattern ?? string.Empty)) ||
            templates.Any(url => Tabs.TabUrls.CouldOpen(url, host)));
    }

    /// <summary>
    /// Whether a trusted token may take <paramref name="host"/> without approval: a name under HomePort's own domain that
    /// nothing else here uses. Anything else (a single-label or loopback name a proxy may call HomePort by, an address,
    /// another domain, one of HomePort's names, a host another owner's tab can open) needs an Admin.
    /// </summary>
    private static async Task<bool> MayClaimAsync(AdminCall call, string host, CancellationToken cancellationToken)
    {
        var options = call.Services.GetRequiredService<HomePortOptions>();
        var gate = await new SettingsStore(call.Db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        var portal = Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url) && url.HostNameType == UriHostNameType.Dns ? url.HostName() : null;
        // Never PublicUrl's parent: under duckdns.org or synology.me that would be other people's names.
        var underOwnDomain = new[] { gate.AppDomain, options.CookieDomain, portal }
            .Select(domain => GateSettings.NormalizeHostName(domain ?? string.Empty).TrimStart('.'))
            .Any(domain => domain.Contains('.', StringComparison.Ordinal) && host.EndsWith("." + domain, StringComparison.Ordinal));
        if (!underOwnDomain || UnknownHosts.IsLoopback(host) || System.Net.IPAddress.TryParse(host, out _) ||
            options.AdditionalHosts.Any(name => GateSettings.NormalizeHostName(name ?? string.Empty) == host))
        {
            return false;
        }

        var owner = call.OwnerScope;
        var tabs = await call.Db.Tabs.AsNoTracking().Where(t => t.Owner != owner).Select(t => new { t.Url, t.LocalUrl }).ToListAsync(cancellationToken);
        return !tabs.SelectMany(tab => new[] { tab.Url, tab.LocalUrl }).Any(address => Tabs.TabUrls.CouldOpen(address, host));
    }

    /// <summary>
    /// <see cref="AppRisk"/> for every app an import changes, compared with <paramref name="saved"/> (read before it); its
    /// LAN networks are gate-wide, never waived.
    /// </summary>
    private static async Task<AdminError?> ImportRiskAsync(AdminCall call, GateImportPlan plan, List<GatedApp> saved, CancellationToken cancellationToken)
    {
        var pastOwn = plan.LanChange is not null;
        foreach (var change in plan.Changes.Where(change => change.ChangesAccess && call.Trust is not null))
        {
            var app = await call.Db.GatedApps.AsNoTracking().FirstAsync(a => a.PathPrefix == null && a.Host == change.Host, cancellationToken);
            pastOwn = pastOwn || await PastOwnAsync(call, saved.FirstOrDefault(a => a.Host == change.Host), app, cancellationToken);
        }

        return AppRisk(call, pastOwn, ImportRisk);
    }

    /// <summary>
    /// Imports <paramref name="text"/> as <c>POST /gate/import</c> and a plan's <c>gate.import</c> step do, inside the caller's transaction.
    /// <paramref name="risk"/> is asked about one that widens access; turning off the app of a docked tab is looked at for both.
    /// </summary>
    internal static async Task<(GateImportPlan Plan, AdminError? Error)> ImportFileAsync(
        AdminCall call, string? text, Func<GateImportPlan, List<GatedApp>, Task<AdminError?>> risk, CancellationToken cancellationToken)
    {
        var saved = await call.Db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null).ToListAsync(cancellationToken);
        var (plan, error) = await GateImport.ImportAsync(
            call.Db, call.Caller, call.Time, call.Services.GetRequiredService<HomePortOptions>(), text, (group, token) => call.ConfirmAsync(group, token), call);
        if (error is not null || plan.Errors.Count > 0)
        {
            return (plan, error);
        }

        return (plan, (IsHighRisk(plan) ? await risk(plan, saved) : null) ?? await ImportTurnsOffAsync(call, plan, saved, cancellationToken));
    }

    /// <summary><see cref="TurnedOffRiskAsync"/> for every app an import turns off.</summary>
    private static async Task<AdminError?> ImportTurnsOffAsync(AdminCall call, GateImportPlan plan, List<GatedApp> saved, CancellationToken cancellationToken)
    {
        foreach (var change in plan.Changes)
        {
            var before = saved.Find(app => app.Host == change.Host);
            if (before is { Enabled: true } &&
                await call.Db.GatedApps.AsNoTracking().FirstOrDefaultAsync(app => app.Id == before.Id, cancellationToken) is { } now &&
                await TurnedOffRiskAsync(call, before, now, cancellationToken) is { } refused)
            {
                return refused;
            }
        }

        return null;
    }

    private static string Refusal(string what) => $"{what} is High risk: it needs a token with admin:high, or an Admin on the gate page.";

    /// <summary>Why turning on an app's identity headers needs an Admin: the approval page's and a token's refusal's words.</summary>
    internal const string IdentityHeadersRisk =
        "Sending the app who's signed in (Remote-User headers), which widens what it trusts: it must be reachable only through HomePort";

    internal const string HeaderRulesRisk = "Changing the headers an app gets or sends (header rules)";

    /// <summary>The import's High-risk part, as a token's refusal and a plan's reason say it.</summary>
    internal const string ImportRisk = "Adding apps, changing who gets in, sending an app who's signed in, or changing header rules";

    /// <summary>An import that adds apps, changes who gets into one, turns on an app's identity headers, changes header rules or replaces the gate's LAN networks.</summary>
    internal static bool IsHighRisk(GateImportPlan? plan) => plan is not null && (plan.LanChange is not null || plan.Changes.Any(change => change.ChangesAccess));

    /// <summary>Loads the gate's saved apps and settings into the running gate, then checks the backends again.</summary>
    internal static async Task ReloadAsync(AdminCall call)
    {
        await call.Services.GetRequiredService<GateConfig>().ReloadAsync();
        _ = call.Services.GetRequiredService<GateHealth>().CheckAllAsync(CancellationToken.None);
    }

    /// <summary>The body as text, or null when it's longer than <paramref name="max"/> characters.</summary>
    internal static async Task<string?> ReadTextAsync(HttpRequest request, int max, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
        var buffer = new char[16 * 1024];
        var text = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (text.Length + read > max)
            {
                return null;
            }

            text.Append(buffer, 0, read);
        }

        return text.ToString();
    }

    private static string Sentence(string problem) => problem.Length > 0 ? char.ToUpperInvariant(problem[0]) + problem[1..] : problem;

    private static AdminError Problem(string message) => new(StatusCodes.Status422UnprocessableEntity, message);

    private static IResult Invalid(string message) => AdminProblem.Result(StatusCodes.Status422UnprocessableEntity, "validation", message);

    private static IResult NotFound() => AdminProblem.Result(StatusCodes.Status404NotFound, "gate.app-not-found", "There's no gated app with that id.");
}
