using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Bookmarks;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Settings;

/// <summary>
/// <c>/api/admin/v1/settings/{area}</c>: the settings of one admin page, read with <c>read</c> and changed with
/// <c>config:apply</c> by the same code the page saves with. A change names only the fields it sets, needs the ETag it was
/// made from, and is saved whole or not at all. See docs/admin-api.md#settings.
/// </summary>
internal static partial class SettingsApiEndpoints
{
    // What each area answers, and what a change may name: the same fields. Classes with defaults, so OpenAPI says no field is required.

    /// <summary>A change that can ask a signed-in person to confirm it's them (<see cref="AdminCall.ConfirmAsync"/>), with what they send for it.</summary>
    internal interface IConfirmed
    {
        string? CurrentPassword { get; }

        /// <summary>From their authenticator app, for someone who has one.</summary>
        string? Code { get; }
    }

    /// <summary>An area with secrets. They're never read back: when one was set last is only part of the ETag, so a new one is a change too.</summary>
    internal interface IWithSecrets
    {
        Dictionary<string, DateTime> SecretsSet { get; }
    }

    /// <summary>
    /// An area with settings that have a default of their own until somebody sets them. Which ones were set isn't shown, but it's
    /// part of the ETag: setting one to the value it has keeps it there, so that's a change.
    /// </summary>
    internal interface IWithChoices
    {
        IReadOnlyList<string> Choices { get; }
    }

    internal class PortalArea
    {
        /// <summary><c>sidebar</c> or <c>launcher</c>.</summary>
        public string? NavigationStyle { get; set; }

        /// <summary><c>top</c> or <c>bottom</c>.</summary>
        public string? UnsortedTabs { get; set; }

        public bool ExpandCategoriesByDefault { get; set; }

        public bool AutoCollapseCategories { get; set; }

        /// <summary><c>none</c> or <c>subtle</c>.</summary>
        public string? IconBackgrounds { get; set; }

        public bool SectionIcons { get; set; }

        /// <summary><c>any</c> or <c>tabs</c>. High risk, like the list.</summary>
        public string? FrameSources { get; set; }

        public List<string>? FrameSourcesList { get; set; }
    }

    internal sealed class PortalChange : PortalArea, IConfirmed
    {
        public string? CurrentPassword { get; set; }

        /// <summary>From their authenticator app, for someone who has one.</summary>
        public string? Code { get; set; }
    }

    internal sealed class BookmarksArea
    {
        public bool Enabled { get; set; }

        /// <summary>The widget's title; empty for the default, "Bookmarks".</summary>
        public string? Header { get; set; }

        public bool ShowHeader { get; set; }
    }

    internal sealed class SpeedtestArea
    {
        public bool Enabled { get; set; }

        public int MenuGroupId { get; set; }
    }

    internal sealed class ChatArea
    {
        public bool Enabled { get; set; }

        /// <summary>Only an Admin changes it.</summary>
        public int GroupId { get; set; }

        public int MessageLoadLimit { get; set; }

        public int RetentionDays { get; set; }
    }

    internal sealed class ProfilePicturesArea
    {
        public bool Sync { get; set; }

        public bool Overwrite { get; set; }

        public bool FromDirectory { get; set; }

        public bool CronEnabled { get; set; }

        public string? CronSchedule { get; set; }

        /// <summary>Show people's pictures from gravatar.com. While it's off, nothing goes there.</summary>
        public bool Gravatar { get; set; }
    }

    private const string FrameRefusal =
        "Which sites HomePort may show in a frame is High risk: changing it needs a token with admin:high, or a person.";

    public static void MapSettingsAdminApi(this RouteGroupBuilder api)
    {
        var settings = api.MapGroup("/settings").WithTags("Settings");
        Map<PortalArea, PortalChange>(settings, "portal", "the portal's menu, and which sites it may show in a frame (High risk to change)", GroupLevels.CoAdmin,
            ReadPortalAsync, SavePortalAsync, confirms: "changing which sites HomePort may show in a frame");
        Map<BookmarksArea, BookmarksArea>(settings, "bookmarks", "the Bookmarks plugin", GroupLevels.CoAdmin, ReadBookmarksAsync, SaveBookmarksAsync);
        Map<SpeedtestArea, SpeedtestArea>(settings, "speedtest", "the Speed test plugin", GroupLevels.CoAdmin, ReadSpeedtestAsync, SaveSpeedtestAsync);
        Map<ChatArea, ChatArea>(settings, "chat", "the Chat plugin", GroupLevels.CoAdmin, ReadChatAsync, SaveChatAsync);
        Map<ProfilePicturesArea, ProfilePicturesArea>(settings, "profile-pictures", "profile picture sync", GroupLevels.Admin, ReadPicturesAsync, SavePicturesAsync);
        Map<MailArea, MailChange>(settings, "mail", "the email server HomePort sends through (High risk to change), except its password", GroupLevels.Admin,
            ReadMailAsync, SaveMailAsync, "changing the email server, its sender address or where its links point", ["password"], GroupLevels.Admin);
        Map<AlertsArea, AlertsChange>(settings, "security-alerts", "which events alert the Admins and where to (High risk to alert less or somewhere else)", GroupLevels.Admin,
            ReadAlertsAsync, SaveAlertsAsync, "switching security alerts off or changing where they go",
            ["webhookUrl", "webhookSecret", "ntfyTopic", "ntfyToken"], GroupLevels.Admin);
        Map<BackupsArea, BackupsArea>(settings, "backups", "the backup schedule and how many to keep (High risk to have fewer)", GroupLevels.Admin,
            ReadBackupsAsync, SaveBackupsAsync, readLevel: GroupLevels.Admin);
        MapSignIn(settings);
        MapSingleSignOn(settings);
    }

    /// <summary>What differs between the areas in who may change them and what happens around it.</summary>
    /// <param name="Write">The scope a token needs.</param>
    /// <param name="Confirms">What a person confirms it's them for, when the save asks.</param>
    /// <param name="Secrets">The body's write-only fields. A token needs <c>secrets:write</c> for them too.</param>
    /// <param name="Saved">Runs once the change is committed.</param>
    private sealed record Rules(string Write, string? Confirms, string[] Secrets, Func<AdminCall, CancellationToken, Task>? Saved = null)
    {
        /// <summary>One of the areas that decide how people sign in (<see cref="SignInChanges"/>).</summary>
        public bool SignIn => Write == AgentScopes.SigninWrite;
    }

    private delegate Task<AdminError?> Save<T, TBody>(AdminCall call, T before, T next, TBody body, CancellationToken cancellationToken);

    /// <typeparam name="T">What the area answers. A <see cref="ReadOnlyAttribute"/> field can't be changed.</typeparam>
    /// <typeparam name="TBody">What a change may name: the same fields, its secrets, and what confirms it's them (<see cref="IConfirmed"/>).</typeparam>
    /// <param name="level">The lowest group that may change the area.</param>
    /// <param name="confirms">What a person confirms it's them for, when the save asks.</param>
    /// <param name="secrets">The body's write-only fields. A token needs <c>secrets:write</c> for them too.</param>
    /// <param name="readLevel">The lowest group that may read it, as on its page.</param>
    private static void Map<T, TBody>(RouteGroupBuilder settings, string area, string what, int level,
        Func<AdminCall, CancellationToken, Task<T>> read, Save<T, TBody> save, string? confirms = null, string[]? secrets = null, int readLevel = GroupLevels.CoAdmin)
        where T : class
        where TBody : class, T
    {
        var rules = new Rules(AgentScopes.ConfigApply, confirms, secrets ?? []);
        DescribeGet<T>(settings.MapGet("/" + area, (AdminCall call, CancellationToken cancellationToken) => GetAsync(call, read, cancellationToken)), area, what, readLevel);
        DescribePatch<T, TBody>(settings.MapPatch("/" + area,
            (AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken) =>
                PatchAsync(call, request, ifMatch, area, read, save, rules, cancellationToken)), area, what, rules.Write, level);
    }

    private static async Task<IResult> GetAsync<T>(AdminCall call, Func<AdminCall, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            var view = await read(call, cancellationToken);
            return ETags.With(TypedResults.Ok(view), ETagOf(view));
        }
        catch (JsonException)
        {
            return Unreadable.ToProblem();
        }
    }

    private static void DescribeGet<T>(RouteHandlerBuilder route, string area, string what, int level)
        where T : class =>
        route.RequireAdminApi(AgentScopes.Read, level)
            .WithName($"settings.{area}.get")
            .WithSummary($"Read {what}")
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status409Conflict);

    private static void DescribePatch<T, TBody>(RouteHandlerBuilder route, string area, string what, string scope, int level)
        where T : class
        where TBody : class, T =>
        route.RequireAdminApi(scope, level)
            .WithName($"settings.{area}.update")
            .WithSummary($"Change {what}: only the fields the body gives. Needs If-Match")
            .Accepts<TBody>("application/json")
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

    /// <summary>What says who somebody is at sign-in now, of <see cref="TokenFields.Parts"/>. One that can't be read counts.</summary>
    private static async Task<IReadOnlyList<string>> InUseAsync(AdminCall call, CancellationToken cancellationToken)
    {
        return
        [
            .. await IsAsync<Auth.LdapSettings>(Auth.LdapSettings.Section, ldap => ldap.UsedForSignIn) ? [TokenFields.Parts[0]] : Array.Empty<string>(),
            .. await IsAsync<Auth.Oidc.OidcSettings>(Auth.Oidc.OidcSettings.Section, oidc => oidc.Enabled) ? [TokenFields.Parts[1]] : Array.Empty<string>(),
        ];

        async Task<bool> IsAsync<TSettings>(string section, Func<TSettings, bool> used)
            where TSettings : class, new()
        {
            try
            {
                return used(await Store(call).GetCheckedAsync<TSettings>(section, cancellationToken));
            }
            catch (JsonException)
            {
                return true;
            }
        }
    }

    private static async Task<IResult> PatchAsync<T, TBody>(AdminCall call, HttpRequest request, string? ifMatch, string area,
        Func<AdminCall, CancellationToken, Task<T>> read, Save<T, TBody> save, Rules rules, CancellationToken cancellationToken,
        Func<TBody, HashSet<string>, CancellationToken, Task>? prepare = null)
        where T : class
        where TBody : class, T
    {
        if (call.MayChange(ItemOwner.HomePort) is { } owner)
        {
            return owner.ToProblem();
        }

        var (body, sent, problem) = await ApiBody.ReadAsync<TBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (rules.Secrets.Where(sent.Contains).ToList() is { Count: > 0 } given)
        {
            if (!call.Allows(AgentScopes.SecretsWrite))
            {
                return new AdminError(StatusCodes.Status403Forbidden, $"Setting {given[0]} needs a token with secrets:write, or an Admin.", Code: "auth.scope").ToProblem();
            }

            if (given.Find(name => Field<TBody>(name).GetValue(body) is null) is { } empty)
            {
                return ApiBody.FieldError(empty, $"Send the new {empty}, or an empty text to remove the stored one.").ToProblem();
            }
        }

        // Also before the transaction, where nobody waits for a provider: this hears from it who it is now.
        try
        {
            if (rules.SignIn && await SignInChanges.CheckOwnerAsync(call, cancellationToken) is { } withoutStep)
            {
                return withoutStep.ToProblem();
            }
        }
        catch (JsonException)
        {
            return Unreadable.ToProblem();
        }

        T view = null!;
        async Task<AdminError?> TryAsync(AdminCall caller)
        {
            // What a refused try left behind.
            caller.Db.ChangeTracker.Clear();
            var asked = new System.Runtime.CompilerServices.StrongBox<bool>();
            caller = caller with { AsksAsLoosening = asked };
            return await AdminWrite.RunAsync(caller.Db, async () =>
            {
                if (rules.SignIn && await SignInChanges.CheckOwnerAsync(caller, cancellationToken) is { } ownerRefused)
                {
                    return ownerRefused;
                }

                var lastAudit = await AdminAudit.LastIdAsync(caller.Db, cancellationToken);
                (view, var next, var refused) = await NextAsync(caller, ifMatch, body, sent, read, cancellationToken);
                var (before, etag) = (view, ETagOf(view));
                if ((refused ?? (rules.SignIn && caller.IsToken ? TokenFields.Refusal(view, next) : null) ?? await save(caller, view, next, body, cancellationToken)) is { } error)
                {
                    return error;
                }

                // Judged by what was saved, so other spaces or the same site twice don't count as a change either.
                view = await read(caller, cancellationToken);
                if (ETagOf(view) == etag)
                {
                    return NothingChanged;
                }

                if (rules.SignIn)
                {
                    SignInChanges.AuditToken(caller, Changed(before, view).Concat(SecretsReplaced(before, view) ? rules.Secrets.Where(sent.Contains) : []).Union(ChoicesOf(view).Except(ChoicesOf(before)))
                        .Select(field => TokenFields.After(area, field, before, view, asked.Value)),
                        caller.IsToken ? await InUseAsync(caller, cancellationToken) : []);
                    await caller.Db.SaveChangesAsync(cancellationToken);
                    // The pages' own code doesn't say what a change came in through.
                    await AdminAudit.StampViaAsync(caller, lastAudit, cancellationToken);
                }

                return null;
            }, cancellationToken);
        }

        AdminError? error;
        try
        {
            if (prepare is not null)
            {
                await prepare(body, sent, cancellationToken);
            }

            if (body is IConfirmed proof && !call.IsToken)
            {
                // The save itself says whether it asks, so it asks for the same as the page. Only then is a password or a code
                // checked, before the transaction, because a directory can be slow.
                var group = ConfirmGroup.SignIn;
                error = await TryAsync(call with { Confirmation = Confirmation.Refusing(Asks, asked => group = asked) });
                if (error == Asks)
                {
                    error = await TryAsync(await SignInProof.ForCallAsync(call, request.HttpContext, group, proof.Code, proof.CurrentPassword, rules.Confirms!));
                }
            }
            else
            {
                error = await TryAsync(call);
            }
        }
        catch (JsonException)
        {
            error = Unreadable;
        }

        if (error is null && rules.Saved is { } saved)
        {
            // It's committed: a caller that hangs up now mustn't leave HomePort working with the old settings.
            await saved(call, CancellationToken.None);
        }

        // Without read, only what the token sent itself: no other settings, and no ETag, which is made of them.
        if (!call.Allows(AgentScopes.Read))
        {
            return error is null || error == NothingChanged
                ? TypedResults.Ok(OnlySent(view, sent))
                : (error.Data is ETags.CurrentETag ? error with { Data = null } : error).ToProblem();
        }

        return error is not null && error != NothingChanged ? error.ToProblem() : ETags.With(TypedResults.Ok(view), ETagOf(view));
    }

    /// <summary>The settings now, and as the body wants them; or why the body or <paramref name="ifMatch"/> doesn't allow a change.</summary>
    private static async Task<(T Now, T Next, AdminError? Refused)> NextAsync<T>(AdminCall call, string? ifMatch, T body, HashSet<string> sent,
        Func<AdminCall, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        where T : class
    {
        var now = await read(call, cancellationToken);
        var next = await read(call, cancellationToken);
        if (string.IsNullOrWhiteSpace(ifMatch) || ifMatch.Split(',', StringSplitOptions.TrimEntries).Contains("*"))
        {
            return (now, next, new AdminError(StatusCodes.Status428PreconditionRequired,
                "Send the ETag of the settings you read in If-Match (not *), so you don't undo a change you haven't seen."));
        }

        if (ETags.Mismatch(ETagOf(now), ifMatch) is { } stale)
        {
            return (now, next, stale);
        }

        foreach (var field in typeof(T).GetProperties().Where(field => sent.Contains(field.Name)))
        {
            var value = field.GetValue(body);
            if (field.IsDefined(typeof(ReadOnlyAttribute), inherit: false))
            {
                if (!Equals(value, field.GetValue(now)))
                {
                    var name = JsonNamingPolicy.CamelCase.ConvertName(field.Name);
                    return (now, next, ApiBody.FieldError(name, $"{name} only says how it is. It can't be set."));
                }

                continue;
            }

            field.SetValue(next, value);
        }

        return (now, next, null);
    }

    private static PropertyInfo Field<TBody>(string name) =>
        typeof(TBody).GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!;

    private static string ETagOf<T>(T view)
        where T : class =>
        view is IWithSecrets { SecretsSet: var set } ? ETags.For(new { view, set = set.OrderBy(secret => secret.Key, StringComparer.Ordinal), choices = ChoicesOf(view) }) : ETags.For(view);

    private static IReadOnlyList<string> ChoicesOf<T>(T view) => view is IWithChoices { Choices: var choices } ? choices : [];

    /// <summary>A secret was saved or removed. One sent back masked wasn't.</summary>
    private static bool SecretsReplaced<T>(T before, T after) =>
        before is IWithSecrets { SecretsSet: var was } && after is IWithSecrets { SecretsSet: var now } && (was.Count != now.Count || was.Except(now).Any());

    /// <summary>The names of the fields that differ, never what's in them.</summary>
    private static IEnumerable<string> Changed<T>(T before, T after) =>
        typeof(T).GetProperties().Where(field => !field.IsDefined(typeof(JsonIgnoreAttribute), inherit: false) && !field.IsDefined(typeof(ReadOnlyAttribute), inherit: false) &&
                JsonSerializer.Serialize(field.GetValue(before)) != JsonSerializer.Serialize(field.GetValue(after)))
            .Select(field => JsonNamingPolicy.CamelCase.ConvertName(field.Name));

    private static Dictionary<string, object?> OnlySent<T>(T view, HashSet<string> sent) =>
        typeof(T).GetProperties().Where(field => sent.Contains(field.Name) && !field.IsDefined(typeof(ReadOnlyAttribute), inherit: false))
            .ToDictionary(field => JsonNamingPolicy.CamelCase.ConvertName(field.Name), field => field.GetValue(view), StringComparer.Ordinal);

    // ---- The areas -------------------------------------------------------------------------------------------

    private static async Task<PortalArea> ReadPortalAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<PortalSettings>(PortalSettings.Section, cancellationToken);
        return new PortalArea
        {
            NavigationStyle = PortalNavigation.Resolve(saved.NavigationStyle, null),
            UnsortedTabs = saved.UnsortedAtBottom ? "bottom" : "top",
            ExpandCategoriesByDefault = saved.ExpandCategoriesByDefault,
            AutoCollapseCategories = saved.AutoCollapseCategories,
            IconBackgrounds = saved.SubtleIconTiles ? "subtle" : "none",
            SectionIcons = saved.SectionIcons,
            FrameSources = PortalSettingsAdmin.FrameSources(saved),
            FrameSourcesList = [.. saved.ExtraFrameSources()],
        };
    }

    private static async Task<AdminError?> SavePortalAsync(AdminCall call, PortalArea before, PortalArea next, PortalChange body, CancellationToken cancellationToken)
    {
        var (edited, invalid) = CheckPortal(next);
        if (edited is null)
        {
            return invalid;
        }

        if (ChangesFrames(before, next) && call.HighRisk("Changing which sites HomePort may show in a frame", FrameRefusal) is { } high)
        {
            return high;
        }

        return await PortalSettingsAdmin.SaveAsync(call, edited, cancellationToken);
    }

    /// <summary>Whether <paramref name="next"/> changes which sites may be framed. Not when it can't be saved anyway.</summary>
    private static bool ChangesFrames(PortalArea before, PortalArea next) =>
        CheckPortal(next).Edited is { } edited &&
        (PortalSettingsAdmin.FrameSources(edited) != before.FrameSources || !edited.ExtraFrameSources().SequenceEqual(before.FrameSourcesList!, StringComparer.Ordinal));

    private static (PortalSettings? Edited, AdminError? Invalid) CheckPortal(PortalArea next)
    {
        if ((OneOf("navigationStyle", next.NavigationStyle, PortalNavigation.Sidebar, PortalNavigation.Launcher)
            ?? OneOf("unsortedTabs", next.UnsortedTabs, "top", "bottom")
            ?? OneOf("iconBackgrounds", next.IconBackgrounds, "none", "subtle")
            ?? OneOf("frameSources", next.FrameSources, PortalSettings.AnyFrameSources, PortalSettings.TabFrameSources)) is { } invalid)
        {
            return (null, invalid);
        }

        var edited = new PortalSettings
        {
            NavigationStyle = next.NavigationStyle!,
            UnsortedTabs = next.UnsortedTabs!,
            ExpandCategoriesByDefault = next.ExpandCategoriesByDefault,
            AutoCollapseCategories = next.AutoCollapseCategories,
            IconBackgrounds = next.IconBackgrounds!,
            SectionIcons = next.SectionIcons,
            FrameSources = next.FrameSources!,
            FrameSourcesList = string.Join('\n', next.FrameSourcesList ?? []),
        };

        // The page leaves out what it can't read while any site is allowed; a caller of the API is told instead.
        var wrong = new List<string>();
        edited.ExtraFrameSources(wrong);
        return wrong.Count > 0 || next.FrameSourcesList?.Any(string.IsNullOrWhiteSpace) == true
            ? (null, ApiBody.FieldError("frameSourcesList", "Each site is an origin such as https://app.example.com, without a path."))
            : (edited, null);
    }

    private static async Task<BookmarksArea> ReadBookmarksAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<BookmarksSettings>(BookmarksSettings.Section, cancellationToken);
        return new BookmarksArea { Enabled = saved.PluginEnabled, Header = saved.Header?.Trim() ?? string.Empty, ShowHeader = saved.ShowTitle };
    }

    private static Task<AdminError?> SaveBookmarksAsync(AdminCall call, BookmarksArea before, BookmarksArea next, BookmarksArea body, CancellationToken cancellationToken) =>
        BookmarkRules.SaveSettingsAsync(call, next.Enabled, next.Header, next.ShowHeader, cancellationToken);

    private static async Task<SpeedtestArea> ReadSpeedtestAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<SpeedtestSettings>(SpeedtestSettings.Section, cancellationToken);
        return new SpeedtestArea { Enabled = saved.Enabled, MenuGroupId = saved.MenuGroupId };
    }

    private static Task<AdminError?> SaveSpeedtestAsync(AdminCall call, SpeedtestArea before, SpeedtestArea next, SpeedtestArea body, CancellationToken cancellationToken) =>
        SpeedtestAdmin.SaveAsync(call, new SpeedtestSettings { Enabled = next.Enabled, MenuGroupId = next.MenuGroupId }, cancellationToken);

    private static async Task<ChatArea> ReadChatAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<ChatSettings>(ChatSettings.Section, cancellationToken);
        return new ChatArea { Enabled = saved.Enabled, GroupId = saved.GroupId, MessageLoadLimit = saved.MessageLoadLimit, RetentionDays = saved.RetentionDays };
    }

    private static async Task<AdminError?> SaveChatAsync(AdminCall call, ChatArea before, ChatArea next, ChatArea body, CancellationToken cancellationToken)
    {
        // The page doesn't let a Co-Admin touch it, and keeps the stored group; here they're told.
        if (next.GroupId != before.GroupId && call.Caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, ChatAdmin.AdminOnly);
        }

        return await ChatAdmin.SaveAsync(call, new ChatSettings
        {
            Enabled = next.Enabled,
            GroupId = next.GroupId,
            MessageLoadLimit = next.MessageLoadLimit,
            RetentionDays = next.RetentionDays,
        }, cancellationToken);
    }

    private static async Task<ProfilePicturesArea> ReadPicturesAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        return new ProfilePicturesArea
        {
            Sync = saved.Sync,
            Overwrite = saved.Overwrite,
            FromDirectory = saved.FromDirectory,
            CronEnabled = saved.CronEnabled,
            CronSchedule = saved.CronSchedule,
            Gravatar = saved.Gravatar,
        };
    }

    private static Task<AdminError?> SavePicturesAsync(AdminCall call, ProfilePicturesArea before, ProfilePicturesArea next, ProfilePicturesArea body, CancellationToken cancellationToken) =>
        AvatarAdmin.SaveAsync(call, new AvatarSettings
        {
            Sync = next.Sync,
            Overwrite = next.Overwrite,
            FromDirectory = next.FromDirectory,
            CronEnabled = next.CronEnabled,
            CronSchedule = next.CronSchedule ?? string.Empty,
            Gravatar = next.Gravatar,
        }, cancellationToken);

    private static SettingsStore Store(AdminCall call) => call.Services.GetRequiredService<SettingsStore>();

    private static AdminError? OneOf(string field, string? value, string first, string second) =>
        value == first || value == second ? null : ApiBody.FieldError(field, $"{field} is {first} or {second}.");

    /// <summary>Not a refusal: undoes the save and its audit entry when the settings are the same as before.</summary>
    private static readonly AdminError NothingChanged = new(StatusCodes.Status200OK, "Nothing changed.");

    /// <summary>The save asked a person to confirm it's them; never answered.</summary>
    private static readonly AdminError Asks = new(StatusCodes.Status403Forbidden, "Confirm it's you.", Code: "stepup.confirm");

    /// <summary>Never overwrites what it can't read.</summary>
    internal static readonly AdminError Unreadable = new(StatusCodes.Status409Conflict,
        "The saved settings can't be read, so they weren't changed. Restore a backup from when they could, on the Backup & restore page.", Code: "settings.unreadable");
}
