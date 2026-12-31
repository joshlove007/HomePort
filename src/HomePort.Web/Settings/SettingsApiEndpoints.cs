using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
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

    internal sealed class PortalArea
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
        "Which sites HomePort may show in a frame is High risk: changing it needs a token with admin:high, or a person on the Portal settings page.";

    public static void MapSettingsAdminApi(this RouteGroupBuilder api)
    {
        var settings = api.MapGroup("/settings").WithTags("Settings");
        Map(settings, "portal", "the portal's menu, and which sites it may show in a frame (High risk to change)", GroupLevels.CoAdmin, ReadPortalAsync, SavePortalAsync);
        Map(settings, "bookmarks", "the Bookmarks plugin", GroupLevels.CoAdmin, ReadBookmarksAsync, SaveBookmarksAsync);
        Map(settings, "speedtest", "the Speed test plugin", GroupLevels.CoAdmin, ReadSpeedtestAsync, SaveSpeedtestAsync);
        Map(settings, "chat", "the Chat plugin", GroupLevels.CoAdmin, ReadChatAsync, SaveChatAsync);
        Map(settings, "profile-pictures", "profile picture sync", GroupLevels.Admin, ReadPicturesAsync, SavePicturesAsync);
    }

    /// <param name="level">The lowest group that may change the area; its page can be read from Co-Admin up.</param>
    private static void Map<T>(RouteGroupBuilder settings, string area, string what, int level,
        Func<SettingsStore, CancellationToken, Task<T>> read, Func<AdminCall, T, T, CancellationToken, Task<AdminError?>> save)
        where T : class, new()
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
                await PatchAsync(call, request, ifMatch, read, save, cancellationToken))
            .RequireAdminApi(AgentScopes.ConfigApply, level)
            .WithName($"settings.{area}.update")
            .WithSummary($"Change {what}: only the fields the body gives. Needs If-Match")
            .Accepts<T>("application/json")
            .Produces<T>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> PatchAsync<T>(AdminCall call, HttpRequest request, string? ifMatch,
        Func<SettingsStore, CancellationToken, Task<T>> read, Func<AdminCall, T, T, CancellationToken, Task<AdminError?>> save, CancellationToken cancellationToken)
        where T : class, new()
    {
        if (call.MayChange(ItemOwner.HomePort) is { } owner)
        {
            return owner.ToProblem();
        }

        var (body, sent, problem) = await ApiBody.ReadAsync<T>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        T view = null!;
        AdminError? error;
        try
        {
            error = await AdminWrite.RunAsync(call.Db, async () =>
            {
                view = await read(Store(call), cancellationToken);
                var etag = ETags.For(view);
                if (string.IsNullOrWhiteSpace(ifMatch) || ifMatch.Split(',', StringSplitOptions.TrimEntries).Contains("*"))
                {
                    return new AdminError(StatusCodes.Status428PreconditionRequired,
                        "Send the ETag of the settings you read in If-Match (not *), so you don't undo a change you haven't seen.");
                }

                if (ETags.Mismatch(etag, ifMatch) is { } changedSince)
                {
                    return changedSince;
                }

                var next = await read(Store(call), cancellationToken);
                foreach (var field in typeof(T).GetProperties().Where(field => sent.Contains(field.Name)))
                {
                    field.SetValue(next, field.GetValue(body));
                }

                if (await save(call, view, next, cancellationToken) is { } refused)
                {
                    return refused;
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
        if ((OneOf("navigationStyle", next.NavigationStyle, PortalNavigation.Sidebar, PortalNavigation.Launcher)
            ?? OneOf("unsortedTabs", next.UnsortedTabs, "top", "bottom")
            ?? OneOf("iconBackgrounds", next.IconBackgrounds, "none", "subtle")
            ?? OneOf("frameSources", next.FrameSources, PortalSettings.AnyFrameSources, PortalSettings.TabFrameSources)) is { } invalid)
        {
            return invalid;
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
        var sites = edited.ExtraFrameSources(wrong);
        if (wrong.Count > 0 || next.FrameSourcesList?.Any(string.IsNullOrWhiteSpace) == true)
        {
            return ApiBody.FieldError("frameSourcesList", "Each site is an origin such as https://app.example.com, without a path.");
        }

        if ((PortalSettingsAdmin.FrameSources(edited) != before.FrameSources || !sites.SequenceEqual(before.FrameSourcesList!, StringComparer.Ordinal))
            && call.HighRisk("Changing which sites HomePort may show in a frame", FrameRefusal) is { } high)
        {
            return high;
        }

        return await PortalSettingsAdmin.SaveAsync(call, edited, cancellationToken);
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
