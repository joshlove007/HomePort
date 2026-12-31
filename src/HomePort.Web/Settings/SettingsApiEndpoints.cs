using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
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
internal static class SettingsApiEndpoints
{
    // What each area answers, and what a change may name: the same fields. Classes with defaults, so OpenAPI says no field is required.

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

    /// <summary>What a signed-in person sends: with these, they confirm it's them before changing what may be framed.</summary>
    internal sealed class PortalChange : PortalArea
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
    }

    private const string FrameRefusal =
        "Which sites HomePort may show in a frame is High risk: changing it needs a token with admin:high, or a person.";

    public static void MapSettingsAdminApi(this RouteGroupBuilder api)
    {
        var settings = api.MapGroup("/settings").WithTags("Settings");
        Map<PortalArea, PortalChange>(settings, "portal", "the portal's menu, and which sites it may show in a frame (High risk to change)", GroupLevels.CoAdmin,
            ReadPortalAsync, SavePortalAsync, new(ChangesFrames, "changing which sites HomePort may show in a frame", body => (body.Code, body.CurrentPassword)));
        Map<BookmarksArea, BookmarksArea>(settings, "bookmarks", "the Bookmarks plugin", GroupLevels.CoAdmin, ReadBookmarksAsync, SaveBookmarksAsync);
        Map<SpeedtestArea, SpeedtestArea>(settings, "speedtest", "the Speed test plugin", GroupLevels.CoAdmin, ReadSpeedtestAsync, SaveSpeedtestAsync);
        Map<ChatArea, ChatArea>(settings, "chat", "the Chat plugin", GroupLevels.CoAdmin, ReadChatAsync, SaveChatAsync);
        Map<ProfilePicturesArea, ProfilePicturesArea>(settings, "profile-pictures", "profile picture sync", GroupLevels.Admin, ReadPicturesAsync, SavePicturesAsync);
    }

    /// <summary>When a signed-in person has to confirm it's them (<see cref="SignInProof"/>), before what, and the body's code and password.</summary>
    private sealed record Proof<T, TBody>(Func<T, T, bool> Needed, string What, Func<TBody, (string? Code, string? Password)> Given);

    /// <typeparam name="T">What the area answers.</typeparam>
    /// <typeparam name="TBody">What a change may name: the same fields, and what confirms it's them where that's asked for.</typeparam>
    /// <param name="level">The lowest group that may change the area; its page can be read from Co-Admin up.</param>
    private static void Map<T, TBody>(RouteGroupBuilder settings, string area, string what, int level,
        Func<SettingsStore, CancellationToken, Task<T>> read, Func<AdminCall, T, T, CancellationToken, Task<AdminError?>> save, Proof<T, TBody>? proof = null)
        where T : class
        where TBody : class, T
    {
        settings.MapGet("/" + area, async (AdminCall call, CancellationToken cancellationToken) =>
            {
                try
                {
                    var view = await read(Store(call), cancellationToken);
                    return ETags.With(TypedResults.Ok(view), ETags.For(view));
                }
                catch (JsonException)
                {
                    return Unreadable.ToProblem();
                }
            })
            .RequireAdminApi(AgentScopes.Read)
            .WithName($"settings.{area}.get")
            .WithSummary($"Read {what}")
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        settings.MapPatch("/" + area, async (AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken) =>
                await PatchAsync(call, request, ifMatch, read, save, proof, cancellationToken))
            .RequireAdminApi(AgentScopes.ConfigApply, level)
            .WithName($"settings.{area}.update")
            .WithSummary($"Change {what}: only the fields the body gives. Needs If-Match")
            .Accepts<TBody>("application/json")
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> PatchAsync<T, TBody>(AdminCall call, HttpRequest request, string? ifMatch,
        Func<SettingsStore, CancellationToken, Task<T>> read, Func<AdminCall, T, T, CancellationToken, Task<AdminError?>> save, Proof<T, TBody>? proof,
        CancellationToken cancellationToken)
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

        T view = null!;
        AdminError? error;
        try
        {
            // Before the write transaction, because a directory can be slow to check a password.
            string? stamp = null;
            if (proof is not null && !call.IsToken)
            {
                var (before, next, refused) = await NextAsync(call, ifMatch, body, sent, read, cancellationToken);
                if (refused is not null)
                {
                    return refused.ToProblem();
                }

                if (proof.Needed(before, next))
                {
                    var (code, password) = proof.Given(body);
                    (stamp, refused) = await SignInProof.ForApiAsync(request.HttpContext, call.Caller, code, password, proof.What);
                    if (refused is not null)
                    {
                        return refused.ToProblem();
                    }

                    // The check may have left the account tracked, as it was before the transaction.
                    call.Db.ChangeTracker.Clear();
                }
            }

            error = await AdminWrite.RunAsync(call.Db, async () =>
            {
                (view, var next, var refused) = await NextAsync(call, ifMatch, body, sent, read, cancellationToken);
                if (refused is null && proof is not null && !call.IsToken && proof.Needed(view, next))
                {
                    refused = await SignInProof.StillAsync(call.Db, call.Caller, stamp, cancellationToken);
                }

                var etag = ETags.For(view);
                if ((refused ?? await save(call, view, next, cancellationToken)) is { } error)
                {
                    return error;
                }

                // Judged by what was saved, so other spaces or the same site twice don't count as a change either.
                view = await read(Store(call), cancellationToken);
                return ETags.For(view) == etag ? NothingChanged : null;
            }, cancellationToken);
        }
        catch (JsonException)
        {
            error = Unreadable;
        }

        return error is not null && error != NothingChanged ? error.ToProblem() : ETags.With(TypedResults.Ok(view), ETags.For(view));
    }

    /// <summary>The settings now, and as the body wants them; or why <paramref name="ifMatch"/> doesn't allow a change.</summary>
    private static async Task<(T Now, T Next, AdminError? Refused)> NextAsync<T>(AdminCall call, string? ifMatch, T body, HashSet<string> sent,
        Func<SettingsStore, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        where T : class
    {
        var now = await read(Store(call), cancellationToken);
        var next = await read(Store(call), cancellationToken);
        if (string.IsNullOrWhiteSpace(ifMatch) || ifMatch.Split(',', StringSplitOptions.TrimEntries).Contains("*"))
        {
            return (now, next, new AdminError(StatusCodes.Status428PreconditionRequired,
                "Send the ETag of the settings you read in If-Match (not *), so you don't undo a change you haven't seen."));
        }

        foreach (var field in typeof(T).GetProperties().Where(field => sent.Contains(field.Name)))
        {
            field.SetValue(next, field.GetValue(body));
        }

        return (now, next, ETags.Mismatch(ETags.For(now), ifMatch));
    }

    // ---- The areas -------------------------------------------------------------------------------------------

    private static async Task<PortalArea> ReadPortalAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var saved = await store.GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken);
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

    private static async Task<AdminError?> SavePortalAsync(AdminCall call, PortalArea before, PortalArea next, CancellationToken cancellationToken)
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

    private static async Task<BookmarksArea> ReadBookmarksAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var saved = await store.GetAsync<BookmarksSettings>(BookmarksSettings.Section, cancellationToken);
        return new BookmarksArea { Enabled = saved.PluginEnabled, Header = saved.Header?.Trim() ?? string.Empty, ShowHeader = saved.ShowTitle };
    }

    private static Task<AdminError?> SaveBookmarksAsync(AdminCall call, BookmarksArea before, BookmarksArea next, CancellationToken cancellationToken) =>
        BookmarkRules.SaveSettingsAsync(call, next.Enabled, next.Header, next.ShowHeader, cancellationToken);

    private static async Task<SpeedtestArea> ReadSpeedtestAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var saved = await store.GetAsync<SpeedtestSettings>(SpeedtestSettings.Section, cancellationToken);
        return new SpeedtestArea { Enabled = saved.Enabled, MenuGroupId = saved.MenuGroupId };
    }

    private static Task<AdminError?> SaveSpeedtestAsync(AdminCall call, SpeedtestArea before, SpeedtestArea next, CancellationToken cancellationToken) =>
        SpeedtestAdmin.SaveAsync(call, new SpeedtestSettings { Enabled = next.Enabled, MenuGroupId = next.MenuGroupId }, cancellationToken);

    private static async Task<ChatArea> ReadChatAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var saved = await store.GetAsync<ChatSettings>(ChatSettings.Section, cancellationToken);
        return new ChatArea { Enabled = saved.Enabled, GroupId = saved.GroupId, MessageLoadLimit = saved.MessageLoadLimit, RetentionDays = saved.RetentionDays };
    }

    private static async Task<AdminError?> SaveChatAsync(AdminCall call, ChatArea before, ChatArea next, CancellationToken cancellationToken)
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

    private static async Task<ProfilePicturesArea> ReadPicturesAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var saved = await store.GetAsync<AvatarSettings>(AvatarSettings.Section, cancellationToken);
        return new ProfilePicturesArea
        {
            Sync = saved.Sync,
            Overwrite = saved.Overwrite,
            FromDirectory = saved.FromDirectory,
            CronEnabled = saved.CronEnabled,
            CronSchedule = saved.CronSchedule,
        };
    }

    private static Task<AdminError?> SavePicturesAsync(AdminCall call, ProfilePicturesArea before, ProfilePicturesArea next, CancellationToken cancellationToken) =>
        AvatarAdmin.SaveAsync(call, new AvatarSettings
        {
            Sync = next.Sync,
            Overwrite = next.Overwrite,
            FromDirectory = next.FromDirectory,
            CronEnabled = next.CronEnabled,
            CronSchedule = next.CronSchedule ?? string.Empty,
        }, cancellationToken);

    private static SettingsStore Store(AdminCall call) => call.Services.GetRequiredService<SettingsStore>();

    private static AdminError? OneOf(string field, string? value, string first, string second) =>
        value == first || value == second ? null : ApiBody.FieldError(field, $"{field} is {first} or {second}.");

    /// <summary>Not a refusal: undoes the save and its audit entry when the settings are the same as before.</summary>
    private static readonly AdminError NothingChanged = new(StatusCodes.Status200OK, "Nothing changed.");

    /// <summary>Never overwrites what it can't read; the page or a restore has to put it right.</summary>
    private static readonly AdminError Unreadable = new(StatusCodes.Status409Conflict,
        "The saved settings can't be read, so they weren't changed. Save them on their admin page.", Code: "settings.unreadable");
}
