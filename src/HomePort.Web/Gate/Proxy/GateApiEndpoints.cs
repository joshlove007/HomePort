using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The built-in gate for scripts and agents (docs/gate.md "Automating the gate"), under <c>/api/v2/gate</c> in the
/// Organizr-style envelope: the apps, their health, the gate-wide settings and the import, with the same checks,
/// audit entries and reload as Admin > Gate. Admins only: an Admin's session (changes from HomePort's own origin only),
/// the install API key, or an API token with <c>gate:read</c>, <c>gate:write</c> or <c>admin</c>. Path-mode apps are
/// read-only here: they share HomePort's origin, so only an Admin in the tab editor changes them. Each caller gets
/// <see cref="ReadsPerMinute"/> reads and <see cref="WritesPerMinute"/> changes a minute.
/// </summary>
internal static class GateApiEndpoints
{
    public const int ReadsPerMinute = 120;
    public const int WritesPerMinute = 30;

    /// <summary>The largest PATCH or PUT body.</summary>
    public const int MaxBodyLength = 64_000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    public static RouteGroupBuilder MapGateApi(this RouteGroupBuilder api)
    {
        var gate = api.MapGroup("/gate");
        gate.RequireCompatGroup(GroupLevels.Admin);
        gate.AddEndpointFilter(LimitAsync);
        gate.MapGet("/apps", ListAsync);
        gate.MapGet("/apps/{id:int}", GetAsync);
        gate.MapPatch("/apps/{id:int}", PatchAsync).RequireCompatFormKey();
        gate.MapGet("/health", HealthAsync);
        gate.MapGet("/settings", GetSettingsAsync);
        gate.MapPut("/settings", PutSettingsAsync).RequireCompatFormKey();
        gate.MapPost("/import", ImportAsync).RequireCompatFormKey();
        return api;
    }

    /// <summary>The body of <c>PUT /api/v2/gate/settings</c>; a field left out stays as it is.</summary>
    internal sealed class SettingsBody
    {
        public bool? ProxyEnabled { get; set; }
        public List<string>? LanNetworks { get; set; }
    }

    private static async ValueTask<object?> LimitAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var read = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
        var token = ApiTokens.ApiTokenAuth.Covering(http);
        var caller = CompatCaller.From(http);
        var who = token is not null ? $"token:{token.Id}" : caller.Id is { } id ? $"user:{id}" : "api-key";
        var limits = http.RequestServices.GetRequiredService<RequestLimits>();
        if (!limits.TryHit($"gate-api-{(read ? "read" : "write")}:{who}", read ? ReadsPerMinute : WritesPerMinute, TimeSpan.FromMinutes(1)))
        {
            http.Response.Headers.RetryAfter = "60";
            return OrganizrResponse.Error("Too many requests; try again in a minute", StatusCodes.Status429TooManyRequests);
        }

        return await next(context);
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var apps = await db.GatedApps.AsNoTracking().OrderBy(a => a.Id).ToListAsync(cancellationToken);
        var names = await NamesAsync(http, db, cancellationToken);
        return OrganizrResponse.Success(new { apps = apps.Select(app => View(app, names)) });
    }

    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } app)
        {
            return NotFound();
        }

        return OrganizrResponse.Success(View(app, await NamesAsync(http, db, cancellationToken)));
    }

    private static async Task<IResult> PatchAsync(
        int id, HttpContext http, HomePortDb db, TimeProvider time, HomePortOptions options, GateConfig config, GateHealth health, CancellationToken cancellationToken)
    {
        if (await ReadTextAsync(http.Request, MaxBodyLength, cancellationToken) is not { } text)
        {
            return OrganizrResponse.Error("Request body is too large", StatusCodes.Status413PayloadTooLarge);
        }

        var (patch, readError) = GateImport.ReadApp(text);
        if (patch is null)
        {
            return Invalid(readError!);
        }

        var caller = CompatCaller.From(http);
        string? outcome = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } existing)
            {
                return new AdminError(StatusCodes.Status404NotFound, "There is no gated app with that id.");
            }

            if (existing.PathPrefix is not null)
            {
                return new AdminError(StatusCodes.Status403Forbidden,
                    "This is a path-mode app: it shares HomePort's origin, so only an Admin signed in to HomePort changes it, in Admin > Tabs (the tab editor).");
            }

            if (existing.TabId is not null && (patch.Host is not null || patch.Group is not null))
            {
                return Problem("This app follows its tab: change its host and group in the tab editor.");
            }

            var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username }).ToListAsync(cancellationToken);
            var groups = await db.Groups.AsNoTracking().Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken);
            var form = GateAdmin.ToForm(existing, users.Select(u => u.Id).ToHashSet(), groups.Select(g => g.Id).ToHashSet());
            form.Host = patch.Host ?? form.Host;
            var problems = new List<string>();
            GateImport.ApplyFields(patch, form, [.. users.Select(u => (u.Id, u.Username))], [.. groups.Select(g => (g.Id, g.Name))], problems);
            if (problems.Count > 0)
            {
                return Problem(string.Join(" ", problems.Select(Sentence)));
            }

            var (app, changed, stageError) = await GateAdmin.StageAppAsync(db, time, options, form);
            if (stageError is not null)
            {
                return stageError;
            }

            if (changed is not { Count: > 0 })
            {
                outcome = "No change";
                return null;
            }

            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, caller, time, "gate.app.update", AdminAudit.Describe("Gated app", app!.Id, app.Host, changed));
            await db.SaveChangesAsync(cancellationToken);
            var names = new GateNames([.. groups.OrderBy(g => g.Id).Select(g => (g.Id, g.Name))], users.ToDictionary(u => u.Id, u => u.Username));
            outcome = GateImport.Changes(changed, app, names, await GateLanAsync(db, time, cancellationToken));
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        if (outcome != "No change")
        {
            await ReloadAsync(config, health);
        }

        db.ChangeTracker.Clear();
        var saved = await db.GatedApps.AsNoTracking().FirstAsync(a => a.Id == id, cancellationToken);
        return OrganizrResponse.Success(View(saved, await NamesAsync(http, db, cancellationToken)), outcome == "No change" ? "No change" : $"Updated: {outcome}");
    }

    private static async Task<IResult> HealthAsync(HomePortDb db, GateConfig config, GateHealth health, CancellationToken cancellationToken)
    {
        var apps = await db.GatedApps.AsNoTracking().OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.Host, a.PathPrefix, a.Enabled, a.Maintenance }).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(new
        {
            gateOn = config.Enabled,
            apps = apps.Select(app => new
            {
                id = app.Id,
                host = app.Host,
                pathPrefix = app.PathPrefix,
                enabled = app.Enabled,
                maintenance = app.Maintenance,
                health = HealthView(app.Id, health, config),
            }),
        });
    }

    private static async Task<IResult> GetSettingsAsync(HomePortDb db, TimeProvider time, HomePortOptions options, GateConfig config, CancellationToken cancellationToken)
    {
        var gate = await new SettingsStore(db, time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return OrganizrResponse.Success(SettingsView(gate, options, config));
    }

    private static async Task<IResult> PutSettingsAsync(
        HttpContext http, HomePortDb db, TimeProvider time, HomePortOptions options, GateConfig config, GateHealth health, CancellationToken cancellationToken)
    {
        if (await ReadTextAsync(http.Request, MaxBodyLength, cancellationToken) is not { } text)
        {
            return OrganizrResponse.Error("Request body is too large", StatusCodes.Status413PayloadTooLarge);
        }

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
            return Invalid("Send a JSON object with proxyEnabled (true or false) and/or lanNetworks (a list of CIDRs); nothing else.");
        }

        if (body.LanNetworks?.FirstOrDefault(network => network.Trim().Any(c => c == ',' || char.IsWhiteSpace(c))) is { } bad)
        {
            return Invalid($"lanNetworks: one network per entry, not \"{bad}\".");
        }

        var caller = CompatCaller.From(http);
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var gate = await new SettingsStore(db, time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
            return await GateAdmin.SaveSettingsAsync(db, caller, time, options, body.ProxyEnabled ?? gate.ProxyEnabled, string.Join(", ", body.LanNetworks ?? gate.LanNetworks));
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        await ReloadAsync(config, health);
        var saved = await new SettingsStore(db, time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken);
        return OrganizrResponse.Success(SettingsView(saved, options, config), "Gate settings saved");
    }

    private static async Task<IResult> ImportAsync(
        HttpContext http, HomePortDb db, TimeProvider time, HomePortOptions options, GateConfig config, GateHealth health, CancellationToken cancellationToken)
    {
        var previewText = http.Request.Query["preview"].ToString();
        if (!bool.TryParse(previewText.Length == 0 ? "true" : previewText, out var preview))
        {
            return Invalid("preview must be true (the default: nothing changes) or false (apply).");
        }

        if (await ReadTextAsync(http.Request, GateImport.MaxLength, cancellationToken) is not { } text)
        {
            return OrganizrResponse.Error("The file is larger than 1 MB.", StatusCodes.Status413PayloadTooLarge);
        }

        var caller = CompatCaller.From(http);
        GateImportPlan plan;
        if (preview)
        {
            plan = await GateImport.PreviewAsync(db, caller, time, options, text);
        }
        else
        {
            GateImportPlan? applied = null;
            await AdminWrite.RunAsync(db, async () =>
            {
                (applied, var importError) = await GateImport.ImportAsync(db, caller, time, options, text);
                return importError;
            }, cancellationToken);
            db.ChangeTracker.Clear();
            plan = applied!;
            if (plan.Errors.Count == 0)
            {
                await ReloadAsync(config, health);
            }
        }

        var data = new
        {
            preview,
            applied = !preview && plan.Errors.Count == 0,
            changes = plan.Changes.Select(change => new { host = change.Host, action = change.Action, details = change.Details }),
            lanChange = plan.LanChange,
            errors = plan.Errors,
        };
        return plan.Errors.Count == 0
            ? OrganizrResponse.Success(data, preview ? "Preview: nothing was changed" : "Imported")
            : OrganizrResponse.Error(plan.Errors.Count == 1 ? plan.Errors[0] : $"{plan.Errors.Count} problems; nothing was imported", StatusCodes.Status422UnprocessableEntity, data);
    }


    /// <summary>What <see cref="View"/> needs besides the app: names for the summary, the gate's LAN, health and the running gate.</summary>
    internal sealed record ViewContext(GateNames Names, IReadOnlyList<System.Net.IPNetwork> GateLan, GateHealth Health, GateConfig Config);

    /// <summary>
    /// An app with every setting, in the import file's words (so it can be sent back), plus who gets in and its health.
    /// <c>owner</c> and <c>ownerRef</c> are reserved for who manages the app (HomePort, Rigging or something external):
    /// null until HomePort records that.
    /// </summary>
    internal static object View(GatedApp app, ViewContext context) => new
    {
        id = app.Id,
        host = app.Host,
        pathPrefix = app.PathPrefix,
        tabId = app.TabId,
        upstream = app.BackendUrl,
        mode = GateImport.ModeName(app.Mode),
        group = app.MinGroupId,
        allowUsers = app.AllowedUserIds.Select(id => context.Names.Users.GetValueOrDefault(id)).OfType<string>(),
        allowGroups = app.AllowedGroupIds,
        lanNetworks = app.LanCidrs,
        signInPaths = app.PathPrefixes,
        paths = app.PathRules.Select(rule => new { prefix = rule.Prefix, access = AccessName(rule.Access), group = rule.MinGroupId }),
        acceptAnyCertificate = app.AcceptAnyCertificate,
        allowLocalBackend = app.AllowLocalBackend,
        preserveHost = app.PreserveHost,
        passPortalCookies = app.PassPortalCookies,
        hostOnlyCookie = app.HostOnlyCookie,
        framing = GateImport.FramingName(app.Framing),
        extraFrameAncestors = app.ExtraFrameAncestors,
        fixHttpRedirects = app.FixHttpRedirects,
        injectBar = app.InjectBar,
        barStyle = app.BarStyle == GateBarStyle.TopBar ? "top-bar" : "pill",
        forwardCookies = app.ForwardCookies == GateCookieForwarding.OnlyNamed ? "only-named" : "all",
        cookieAllowList = app.CookieAllowList,
        activityTimeoutSeconds = GateRules.IsActivityTimeout(app.ActivityTimeoutSeconds) ? app.ActivityTimeoutSeconds : GateRules.DefaultActivityTimeoutSeconds,
        connectTimeoutSeconds = app.ConnectTimeoutSeconds,
        maxRequestBodyMegabytes = app.MaxRequestBodyMegabytes,
        sameOriginConfirmed = app.SameOriginConfirmed,
        enabled = app.Enabled,
        maintenance = app.Maintenance,
        maintenanceMessage = app.MaintenanceMessage,
        whoGetsIn = GateSummary.For(app, context.GateLan, context.Names).Text,
        health = HealthView(app.Id, context.Health, context.Config),
        owner = (string?)null,
        ownerRef = (string?)null,
    };

    private static object HealthView(int id, GateHealth health, GateConfig config)
    {
        var status = health.Status(id);
        return new
        {
            status = status is null ? "unknown" : status.Up ? "up" : "down",
            statusCode = status?.StatusCode,
            problem = status?.Problem,
            @checked = status?.Checked,
            served = config.Find(id) is not null,
        };
    }

    private static object SettingsView(GateSettings gate, HomePortOptions options, GateConfig config) => new
    {
        proxyEnabled = gate.ProxyEnabled,
        // On and with a public URL: what the gate really does now.
        active = config.Enabled,
        lanNetworks = gate.LanNetworks,
        appDomain = gate.AppDomain,
        // Set by HomePort__ environment variables; read-only here.
        portalHost = config.PortalHost,
        additionalHosts = options.AdditionalHosts,
        unknownHosts = options.UnknownHosts switch
        {
            UnknownHostAnswer.Redirect => "redirect",
            UnknownHostAnswer.Allow => "allow",
            _ => "not-found",
        },
        accessLog = options.GateAccessLog,
    };

    private static string AccessName(GatePathAccess access) => access switch
    {
        GatePathAccess.Public => "public",
        GatePathAccess.SignIn => "sign-in",
        GatePathAccess.LanOnly => "lan-only",
        _ => "app",
    };

    private static async Task<ViewContext> NamesAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username }).ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken);
        var services = http.RequestServices;
        return new ViewContext(
            new GateNames([.. groups.Select(g => (g.Id, g.Name))], users),
            await GateLanAsync(db, services.GetRequiredService<TimeProvider>(), cancellationToken),
            services.GetRequiredService<GateHealth>(),
            services.GetRequiredService<GateConfig>());
    }

    private static async Task<IReadOnlyList<System.Net.IPNetwork>> GateLanAsync(HomePortDb db, TimeProvider time, CancellationToken cancellationToken) =>
        GateRules.ParseNetworks((await new SettingsStore(db, time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).LanNetworks?.OfType<string>() ?? []).Networks;

    private static async Task ReloadAsync(GateConfig config, GateHealth health)
    {
        await config.ReloadAsync();
        _ = health.CheckAllAsync(CancellationToken.None);
    }

    /// <summary>The body as text, or null when it's longer than <paramref name="max"/> characters.</summary>
    private static async Task<string?> ReadTextAsync(HttpRequest request, int max, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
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

    private static IResult Invalid(string message) => OrganizrResponse.Error(message, StatusCodes.Status422UnprocessableEntity);

    private static IResult NotFound() => OrganizrResponse.Error("There is no gated app with that id.", StatusCodes.Status404NotFound);
}
