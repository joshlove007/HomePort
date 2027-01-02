using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Backups;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Address;

/// <summary>
/// Confirming a change (a plain form post, so it's judged by a real request through the proxy) and the admin API's
/// <c>/address</c>.
/// </summary>
internal static class AddressEndpoints
{
    public const string PagePath = "/admin/address";
    public const string ConfirmPath = PagePath + "/confirm";
    public const string IdField = "id";
    public const string ResultParameter = "confirmed";

    /// <summary><see cref="Problem"/>'s code for a request over a connection from before the change.</summary>
    public const string OldConnection = "connection";

    /// <summary>The page's code when the person has to confirm it's them first (<see cref="AddressChanges.ConfirmAsync"/>).</summary>
    public const string NotConfirmed = "confirm";

    /// <summary>The page's code when what's saved can't be read any more, so the change can't be kept.</summary>
    public const string Unreadable = "unreadable";

    private const string AgainParameter = "again";

    internal sealed record SettingView(object? Value, string Source, object? Compose);

    internal sealed record PendingView(string Until, string? By);

    internal sealed record AddressView(
        SettingView PublicUrl, SettingView TrustedProxyNetworks, SettingView FrameAncestors, SettingView CookieDomain, SettingView AdditionalHosts, PendingView? Pending)
    {
        /// <summary>After a change: what else depends on the values, as the page says it.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Notes { get; init; }
    }

    internal sealed class AddressBody
    {
        public string? PublicUrl { get; set; }
        public List<string>? TrustedProxyNetworks { get; set; }
        public List<string>? FrameAncestors { get; set; }
        public string? CookieDomain { get; set; }
        public List<string>? AdditionalHosts { get; set; }

        [Description("Settings to give back to their Compose values, by name.")]
        public List<string>? UseCompose { get; set; }

        [Description("When the public address moves, the old name goes on answering as an additional one. True when left out.")]
        public bool? KeepOldHost { get; set; }

        [Description("Always refused with 422: only an Admin accepts warnings, by approving a plan with the step address.update.")]
        public bool? AcceptWarnings { get; set; }
    }

    public static void AddHomePortAddress(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<AddressChanges>();
        builder.Services.AddHostedService(services => services.GetRequiredService<AddressChanges>());
    }

    /// <summary>After the gate and the check of HomePort's names, before sign-in: see <see cref="AddressChanges.ArrivedAsync"/>.</summary>
    public static void UseAddressChanges(this IApplicationBuilder app)
    {
        var changes = app.ApplicationServices.GetRequiredService<AddressChanges>();
        app.Use(async (http, next) =>
        {
            await changes.ArrivedAsync(http);
            await next(http);
        });
    }

    public static void MapAddressEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost(ConfirmPath, ConfirmAsync).RequireGroup(GroupLevels.Admin);

    public static void MapAddressAdminApi(this RouteGroupBuilder api)
    {
        var address = api.MapGroup("/address").WithTags("Address");
        address.MapGet("", GetAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("address.get")
            .WithSummary("Read HomePort's address and network settings, where each value comes from, and a change waiting to be confirmed")
            .Produces<AddressView>()
            .ProducesProblem(StatusCodes.Status409Conflict);
        address.MapPatch("", PatchAsync)
            .RequireAdminApi(AgentScopes.AddressWrite, GroupLevels.Admin, AdminRisk.High)
            .WithName("address.update")
            .WithSummary("Change address and network settings; undone after 2 minutes unless an Admin keeps them on the admin page")
            .WithDescription("For a script's token with address:write, read and admin:high. Needs If-Match with the ETag you read. " +
                             "A change with warnings is refused (422 address.warnings): send it as a plan with the step address.update, and the Admin who approves it accepts them. " +
                             "After a token's change that nobody kept, all tokens wait 10 minutes before the next one (429 with Retry-After).")
            .Accepts<AddressBody>("application/json")
            .Produces<AddressView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> ConfirmAsync(HttpContext http, IAntiforgery antiforgery, AddressChanges changes, HomePortDb db, HomePortOptions options)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var id = (await http.Request.ReadFormAsync(http.RequestAborted))[IdField].ToString();
        var (settings, _) = await changes.ReadAsync(db, http.RequestAborted);
        var problem = settings.Pending is { } pending && pending.Id == id
            ? Problem(http, options, pending) ?? SectionProblem(http, http.RequestServices.GetServices<ITriedSetting>(), pending)
            : null;
        if (problem == OldConnection && !http.Request.Query.ContainsKey(AgainParameter))
        {
            // It was on its way when the settings changed. This connection closes with the answer, and the browser posts the
            // same form again by itself over a new one: the idle ones are gone (OpenConnections).
            return Results.LocalRedirect($"{ConfirmPath}?{AgainParameter}=1", preserveMethod: true);
        }

        if (problem is null)
        {
            var call = AdminCall.ForPage(http.RequestServices, CurrentUser.From(http));
            var error = await AdminWrite.RunAsync(db, () => changes.ConfirmAsync(call, id, CancellationToken.None), CancellationToken.None);
            problem = error is null ? "yes" : error.Ask is not null ? NotConfirmed : error.Code == AddressChanges.UnreadableCode ? Unreadable : "expired";
            if (error is null)
            {
                await changes.RefreshAsync(CancellationToken.None);
            }
        }

        return Results.LocalRedirect($"{PagePath}?{ResultParameter}={problem}");
    }

    /// <summary>The same as <see cref="Problem"/>, for the other settings the change covers.</summary>
    internal static string? SectionProblem(HttpContext http, IEnumerable<ITriedSetting> tried, PendingAddress pending) =>
        pending.Sections.Select(before => tried.FirstOrDefault(setting => setting.Section == before.Section)?.Problem(http, before.Json)).FirstOrDefault(found => found is not null);

    /// <summary>
    /// Why this request doesn't prove that the new settings work, as the page's code for it, or null when it does: it has to
    /// come to the public address, over https when that is https, with the proxy's headers believed. A change of the address
    /// or the proxies is confirmed by a page that is itself at the public address, scheme and port included: the browser says
    /// so in <c>Origin</c>, which no proxy shortens, unlike <c>Host</c>.
    /// </summary>
    internal static string? Problem(HttpContext http, HomePortOptions options, PendingAddress pending)
    {
        var address = options.Address;
        if (address.PortalHost is { } host && GateSettings.NormalizeHostName(http.Request.HostName()) != host)
        {
            return "host";
        }

        if (!pending.ChecksConnection)
        {
            return null;
        }

        if (HttpMethods.IsPost(http.Request.Method) && address.PortalOrigin is { } origin &&
            GateFramingRewrite.NormalizeOrigin(http.Request.Headers.Origin.ToString()) != origin)
        {
            return "host";
        }

        // A trusted proxy's X-Forwarded-Proto is used up by the middleware; what is left was ignored.
        if (!TrustedProxy.IsDirectPeer(http) && UntrustedProxyWarning.HasForwardedHeaders(http.Request.Headers))
        {
            return "proxy";
        }

        return address.PublicUrl?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) == true && !http.Request.IsHttps ? "https" : null;
    }

    /// <summary>
    /// Whether this page was asked for at the new public address. Without an <c>Origin</c> (pages have none) the port has to be
    /// in <c>Host</c> or in what a trusted proxy names; when neither says it, the change keeps its two minutes.
    /// </summary>
    internal static bool Reached(HttpContext http, HomePortOptions options, PendingAddress pending) =>
        Problem(http, options, pending) is null &&
        (options.Address.PortalOrigin is not { } origin || OriginOf(http, http.Request.Authority()) == origin || OriginOf(http, TrustedProxy.ForwardedHost(http)) == origin);

    private static string? OriginOf(HttpContext http, string? host) => host is null ? null : GateFramingRewrite.NormalizeOrigin($"{http.Request.Scheme}://{host}");

    private static async Task<IResult> GetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        try
        {
            var view = await ViewAsync(call, cancellationToken);
            return ETags.With(TypedResults.Ok(view), ETags.For(view));
        }
        catch (JsonException)
        {
            return CantRead.ToProblem();
        }
    }

    /// <summary>For a damaged section: nothing it holds is shown as if it were the Compose values, and no token writes over it.</summary>
    private static readonly AdminError CantRead = new(StatusCodes.Status409Conflict,
        "The saved address and network settings can't be read. An Admin sets them up again on the Address and network page first, or restores a backup from when they could.",
        Code: AddressChanges.UnreadableCode);

    private static async Task<IResult> PatchAsync(
        AdminCall call, HttpRequest request, AddressChanges changes, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        if (!call.IsToken)
        {
            return AddressChanges.PageOnly.ToProblem();
        }

        // It sends the ETag it read, and the answer holds every value.
        if (!call.Allows(AgentScopes.Read))
        {
            return new AdminError(StatusCodes.Status403Forbidden, $"This token doesn't have the {AgentScopes.Read} scope.", Code: "auth.scope").ToProblem();
        }

        var (body, sent, problem) = await ApiBody.ReadAsync<AddressBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var (edit, invalid) = EditOf(body, sent);
        if (edit is null)
        {
            return ApiBody.Invalid("Some of the fields can't be used.", invalid);
        }

        // Before the transaction, where nobody waits for a provider, and again in it.
        const string What = "HomePort's address and network settings";
        if ((ETags.Missing(ifMatch) ?? await SignInChanges.CheckOwnerAsync(call, cancellationToken, What)) is { } early)
        {
            return early.ToProblem();
        }

        AddressCheck? check = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await SignInChanges.CheckOwnerAsync(call, cancellationToken, What) is { } refused)
            {
                return refused;
            }

            string current;
            try
            {
                current = ETags.For(await ViewAsync(call, cancellationToken));
            }
            catch (JsonException)
            {
                return CantRead;
            }

            if (ETags.Mismatch(current, ifMatch) is { } changed)
            {
                return changed;
            }

            (var refusal, check) = await changes.SaveAsync(call, edit, requestHost: null, code: null, cancellationToken);
            return refusal;
        }, cancellationToken);
        if (error is not null)
        {
            return check is { Errors.Count: > 0 } ? ApiBody.Invalid("Some address settings can't be used.", ByField(check))
                : error.Code == "address.warnings" ? (error with { Detail = NeedsPlan, Extra = new Dictionary<string, object?> { ["warnings"] = check!.Warnings } }).ToProblem()
                : error.ToProblem();
        }

        // Committed: finish even when the caller has gone.
        await changes.RefreshAsync(CancellationToken.None);
        var view = await ViewAsync(call, CancellationToken.None);
        return ETags.With(TypedResults.Ok(view with { Notes = check?.Notes ?? [] }), ETags.For(view));
    }

    private const string NeedsPlan = "Only an Admin accepts warnings. Make a plan with the step address.update (POST /plans) and the same fields: whoever approves it sees them and decides.";

    private static Dictionary<string, string[]> ByField(AddressCheck check) => check.Errors.ToDictionary(e => e.Key, e => new[] { e.Value });

    /// <summary>What a body asks for, for a direct change and a plan's step, or what's wrong with its fields.</summary>
    internal static (AddressEdit? Edit, Dictionary<string, string[]>? Errors) EditOf(AddressBody body, IReadOnlySet<string> sent)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (name, value) in new (string, object?)[]
        {
            (AddressRules.PublicUrlField, body.PublicUrl), (AddressRules.NetworksField, body.TrustedProxyNetworks), (AddressRules.FrameSitesField, body.FrameAncestors),
            (AddressRules.CookieDomainField, body.CookieDomain), (AddressRules.HostsField, body.AdditionalHosts),
        })
        {
            if (sent.Contains(name) && value is null)
            {
                errors[name] = ["Send a value. An empty one means none; useCompose gives the setting back to Compose."];
            }
        }

        if (sent.Contains("useCompose") && (body.UseCompose is null || body.UseCompose.Exists(name => name is null)))
        {
            errors["useCompose"] = [$"List the names of settings to give back to Compose: {string.Join(", ", AddressRules.Fields)}."];
        }
        else if (body.UseCompose?.Find(name => !AddressRules.Fields.Contains(name) || sent.Contains(name)) is { } wrong)
        {
            errors["useCompose"] = [$"\"{wrong}\" isn't one of {string.Join(", ", AddressRules.Fields)}, or it's also set in this request."];
        }

        if (sent.Contains("keepOldHost") && body.KeepOldHost is null)
        {
            errors["keepOldHost"] = ["Send true or false."];
        }

        if (sent.Contains("acceptWarnings"))
        {
            errors["acceptWarnings"] = [NeedsPlan];
        }

        return errors.Count > 0 ? (null, errors) : (new AddressEdit(
            new AddressValues
            {
                PublicUrl = body.PublicUrl,
                TrustedProxyNetworks = body.TrustedProxyNetworks,
                FrameAncestors = body.FrameAncestors,
                CookieDomain = body.CookieDomain,
                AdditionalHosts = body.AdditionalHosts,
            },
            (body.UseCompose ?? []).ToHashSet(StringComparer.Ordinal), body.KeepOldHost ?? true, AcceptWarnings: false), null);
    }

    /// <summary>
    /// A plan's step: the same change as <c>PATCH</c>, tried when the plan is applied. Whoever approves the plan accepts
    /// <see cref="AddressCheck.Warnings"/>.
    /// </summary>
    internal static async Task<(AdminError? Error, AddressCheck? Check)> StepAsync(AdminCall call, JsonElement? step, CancellationToken cancellationToken)
    {
        var (body, sent, unreadable) = ApiBody.Parse<AddressBody>(step ?? default);
        if (body is null)
        {
            return (Invalid(unreadable!), null);
        }

        var (edit, invalid) = EditOf(body, sent);
        return edit is null
            ? (Invalid(string.Join(" ", invalid!.Select(field => $"{field.Key}: {string.Join(" ", field.Value)}"))), null)
            : await call.Services.GetRequiredService<AddressChanges>().SaveAsync(call, edit, call.RequestHost, code: null, cancellationToken);

        static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message, Code: "validation");
    }

    /// <exception cref="JsonException">What's saved can't be read (<see cref="SettingsCheck.CanBeRead"/>).</exception>
    internal static async Task<AddressView> ViewAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var compose = call.Services.GetRequiredService<HomePortOptions>().Compose;
        var (settings, json, _) = await AddressSettings.ReadAsync(call.Db, cancellationToken);
        if (json is not null && !SettingsCheck.CanBeRead(AddressSettings.Section, json))
        {
            throw new JsonException("The address settings can't be read.");
        }

        var saved = settings.Saved;
        return new AddressView(
            View(saved.PublicUrl, compose.PublicUrl), View(saved.TrustedProxyNetworks, compose.TrustedProxyNetworks), View(saved.FrameAncestors, compose.FrameAncestors),
            View(saved.CookieDomain, compose.CookieDomain), View(saved.AdditionalHosts, compose.AdditionalHosts),
            settings.Pending is { } pending ? new PendingView(pending.Until.ToString("O", CultureInfo.InvariantCulture), pending.By) : null);

        static SettingView View(object? value, object? compose) => new(value ?? compose, value is null ? "compose" : "saved", compose);
    }
}
