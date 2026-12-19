using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace HomePort.Web.Announcements;

/// <summary>What the announcement editor sends: the fields of an <see cref="Announcement"/>, times in UTC.</summary>
internal sealed class AnnouncementDraft
{
    public string Title { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public AnnouncementSeverity Severity { get; set; }

    public DateTime? Starts { get; set; }

    public DateTime? Ends { get; set; }

    /// <summary>Empty: everyone signed in.</summary>
    public List<int> GroupIds { get; set; } = [];

    public bool Public { get; set; }

    public bool Dismissible { get; set; } = true;

    /// <summary>On an edit: show it again to the people who closed it.</summary>
    public bool ShowAgain { get; set; }

    public static AnnouncementDraft From(Announcement announcement) => new()
    {
        Title = announcement.Title,
        Text = announcement.Text,
        Severity = announcement.Severity,
        Starts = announcement.Starts,
        Ends = announcement.Ends,
        GroupIds = [.. announcement.GroupIds],
        Public = announcement.Public,
        Dismissible = announcement.Dismissible,
    };
}

/// <summary>
/// Announcements: who sees which, closing one, and the admin's changes (Admins only, audited). Co-Admins can't manage
/// them, because an announcement speaks to everyone, the sign-in page included.
/// </summary>
internal static class AnnouncementRules
{
    public const int TitleLimit = 120;
    public const int TextLimit = 2000;
    public const string AdminOnly = "Only admins can manage announcements.";

    public static bool IsActive(Announcement announcement, DateTime now) =>
        (announcement.Starts is null || announcement.Starts <= now) && (announcement.Ends is null || announcement.Ends > now);

    public static bool Targets(Announcement announcement, int groupId) =>
        announcement.GroupIds.Count == 0 || announcement.GroupIds.Contains(groupId);

    /// <summary>
    /// The announcements showing for <paramref name="caller"/> now, most severe first: for someone signed in, the ones
    /// for everyone or their group that they haven't closed; for a guest, only public ones.
    /// </summary>
    public static async Task<List<Announcement>> ForCallerAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken)
    {
        if (caller.Id is not { } userId)
        {
            return await PublicAsync(db, now, cancellationToken);
        }

        var active = await ActiveAsync(db, now, cancellationToken);
        var closed = await db.AnnouncementDismissals.AsNoTracking()
            .Where(d => d.UserId == userId)
            .Select(d => d.AnnouncementId)
            .ToListAsync(cancellationToken);
        return Ordered(active.Where(a => Targets(a, caller.GroupId) && !(a.Dismissible && closed.Contains(a.Id))));
    }

    /// <summary>What the sign-in page (and a guest) sees: public announcements for everyone. Nobody can close these.</summary>
    public static async Task<List<Announcement>> PublicAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken) =>
        Ordered((await ActiveAsync(db, now, cancellationToken)).Where(a => a.Public && a.GroupIds.Count == 0));

    private static Task<List<Announcement>> ActiveAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken) =>
        db.Announcements.AsNoTracking()
            .Where(a => (a.Starts == null || a.Starts <= now) && (a.Ends == null || a.Ends > now))
            .ToListAsync(cancellationToken);

    private static List<Announcement> Ordered(IEnumerable<Announcement> announcements) =>
        [.. announcements.OrderByDescending(a => a.Severity).ThenByDescending(a => a.Starts ?? a.Created).ThenByDescending(a => a.Id)];

    /// <summary>
    /// Closes announcement <paramref name="id"/> for the caller, if it's one they see now and may close. Closing one
    /// twice is fine. False when there's nothing they could close.
    /// </summary>
    public static async Task<bool> DismissAsync(HomePortDb db, CurrentUser caller, int id, DateTime now, CancellationToken cancellationToken)
    {
        if (caller.Id is not { } userId ||
            await db.Announcements.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } announcement ||
            !announcement.Dismissible || !IsActive(announcement, now) || !Targets(announcement, caller.GroupId))
        {
            return false;
        }

        if (!await db.AnnouncementDismissals.AnyAsync(d => d.AnnouncementId == id && d.UserId == userId, cancellationToken))
        {
            var dismissal = db.AnnouncementDismissals.Add(new AnnouncementDismissal { AnnouncementId = id, UserId = userId, Time = now });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Closed in another tab at the same moment is fine: it's closed either way.
                if (!await ClosedMeanwhileAsync(db, dismissal, cancellationToken))
                {
                    throw;
                }
            }
        }

        return true;
    }

    // Only a dismissal that is really stored counts; any other failure (the announcement deleted meanwhile, a locked
    // database) reaches the caller, so the close button comes back.
    private static async Task<bool> ClosedMeanwhileAsync(
        HomePortDb db, EntityEntry<AnnouncementDismissal> dismissal, CancellationToken cancellationToken)
    {
        dismissal.State = EntityState.Detached;
        var (announcementId, userId) = (dismissal.Entity.AnnouncementId, dismissal.Entity.UserId);
        return await db.AnnouncementDismissals.AsNoTracking().AnyAsync(d => d.AnnouncementId == announcementId && d.UserId == userId, cancellationToken);
    }

    /// <summary>
    /// Takes a group that is being deleted out of every announcement's audience, in the caller's transaction: its id can
    /// be given to the next new group. An announcement left without any group is deleted rather than shown to everyone.
    /// </summary>
    public static async Task ForgetGroupAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int groupId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var targeted = (await db.Announcements.ToListAsync(cancellationToken)).Where(a => a.GroupIds.Contains(groupId));
        foreach (var announcement in targeted)
        {
            announcement.GroupIds = [.. announcement.GroupIds.Where(g => g != groupId)];
            if (announcement.GroupIds.Count == 0)
            {
                db.Announcements.Remove(announcement);
                AdminAudit.Add(db, caller, time, "announcement.delete",
                    string.Create(CultureInfo.InvariantCulture, $"{Describe(announcement)}; its only group, {groupId}, was deleted"));
            }
            else
            {
                announcement.Updated = now;
                AdminAudit.Add(db, caller, time, "announcement.update",
                    string.Create(CultureInfo.InvariantCulture, $"{Describe(announcement)}: groups; group {groupId} was deleted"));
            }
        }
    }

    /// <summary>Every announcement, newest first, with how many people closed each.</summary>
    public static async Task<List<(Announcement Announcement, int Dismissed)>> ListAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var announcements = await db.Announcements.AsNoTracking().OrderByDescending(a => a.Id).ToListAsync(cancellationToken);
        var counts = await db.AnnouncementDismissals.AsNoTracking()
            .GroupBy(d => d.AnnouncementId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        return [.. announcements.Select(a => (a, counts.GetValueOrDefault(a.Id)))];
    }

    /// <summary>Adds an announcement (<paramref name="id"/> null) or changes one. Returns its id.</summary>
    public static async Task<(int Id, AdminError? Error)> SaveAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, int? id, AnnouncementDraft draft, CancellationToken cancellationToken)
    {
        if (caller is not { Id: not null, GroupId: GroupLevels.Admin })
        {
            return (0, new AdminError(StatusCodes.Status403Forbidden, AdminOnly));
        }

        draft.Title ??= string.Empty;
        draft.Text ??= string.Empty;
        draft.GroupIds ??= [];
        if (await CheckAsync(db, draft, cancellationToken) is { } invalid)
        {
            return (0, invalid);
        }

        var now = time.GetUtcNow().UtcDateTime;
        Announcement announcement;
        List<string> changed = [];
        if (id is { } existingId)
        {
            if (await db.Announcements.FirstOrDefaultAsync(a => a.Id == existingId, cancellationToken) is not { } found)
            {
                return (0, new AdminError(StatusCodes.Status404NotFound, "That announcement is gone already"));
            }

            announcement = found;
            changed = Changes(AnnouncementDraft.From(found), draft);
        }
        else
        {
            announcement = new Announcement { Title = draft.Title, Created = now };
            db.Announcements.Add(announcement);
        }

        announcement.Title = draft.Title.Trim();
        announcement.Text = draft.Text.Trim();
        announcement.Severity = draft.Severity;
        announcement.Starts = draft.Starts;
        announcement.Ends = draft.Ends;
        announcement.GroupIds = [.. draft.GroupIds.Distinct().Order()];
        announcement.Public = draft.Public;
        announcement.Dismissible = draft.Dismissible;
        announcement.Updated = now;
        await db.SaveChangesAsync(cancellationToken);

        if (id is null)
        {
            AdminAudit.Add(db, caller, time, "announcement.create", $"{Describe(announcement)}; {Summary(announcement)}");
        }
        else
        {
            var shownAgain = draft.ShowAgain
                ? await db.AnnouncementDismissals.Where(d => d.AnnouncementId == announcement.Id).ExecuteDeleteAsync(cancellationToken)
                : 0;
            if (shownAgain > 0)
            {
                changed.Add(string.Create(CultureInfo.InvariantCulture, $"shown again to {shownAgain} who closed it"));
            }

            AdminAudit.Add(db, caller, time, "announcement.update",
                changed.Count == 0 ? Describe(announcement) : $"{Describe(announcement)}: {string.Join(", ", changed)}; {Summary(announcement)}");
        }

        await db.SaveChangesAsync(cancellationToken);
        return (announcement.Id, null);
    }

    public static async Task<AdminError?> DeleteAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int id, CancellationToken cancellationToken)
    {
        if (caller is not { Id: not null, GroupId: GroupLevels.Admin })
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        if (await db.Announcements.FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } announcement)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That announcement is gone already");
        }

        db.Announcements.Remove(announcement);
        AdminAudit.Add(db, caller, time, "announcement.delete", Describe(announcement));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Why the draft can't be saved, or null.</summary>
    internal static async Task<AdminError?> CheckAsync(HomePortDb db, AnnouncementDraft draft, CancellationToken cancellationToken)
    {
        var title = draft.Title?.Trim() ?? string.Empty;
        if (title.Length == 0)
        {
            return Invalid("Give the announcement a title.");
        }

        if (title.Length > TitleLimit || title.Any(char.IsControl))
        {
            return Invalid($"Use a title of at most {TitleLimit} characters, on one line.");
        }

        if ((draft.Text?.Trim().Length ?? 0) > TextLimit)
        {
            return Invalid($"Keep the text to {TextLimit} characters at most.");
        }

        if (!Enum.IsDefined(draft.Severity))
        {
            return Invalid("Choose how it shows: info, warning or critical.");
        }

        if (draft.Starts is { } starts && draft.Ends is { } ends && ends <= starts)
        {
            return Invalid("The end has to be after the start.");
        }

        if (draft.GroupIds.Count > 0)
        {
            var known = await db.Groups.AsNoTracking().Where(g => g.Id != GroupLevels.Guest).Select(g => g.Id).ToListAsync(cancellationToken);
            if (draft.GroupIds.Any(g => !known.Contains(g)))
            {
                return Invalid("One of the chosen groups doesn't exist any more. Choose again.");
            }

            if (draft.Public)
            {
                return Invalid("Only an announcement for everyone can show on the sign-in page.");
            }
        }

        return null;
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);

    private static List<string> Changes(AnnouncementDraft before, AnnouncementDraft after)
    {
        List<string> changed = [];
        void Check(bool differs, string name)
        {
            if (differs)
            {
                changed.Add(name);
            }
        }

        Check(before.Title != after.Title.Trim(), "title");
        Check(before.Text != after.Text.Trim(), "text");
        Check(before.Severity != after.Severity, "severity");
        Check(before.Starts != after.Starts, "starts");
        Check(before.Ends != after.Ends, "ends");
        Check(!before.GroupIds.Order().SequenceEqual(after.GroupIds.Distinct().Order()), "groups");
        Check(before.Public != after.Public, "public");
        Check(before.Dismissible != after.Dismissible, "dismissible");
        return changed;
    }

    private static string Describe(Announcement announcement) => AdminAudit.Describe("Announcement", announcement.Id, announcement.Title);

    // "warning; for everyone; public; can be closed; from now; until 2026-12-21 10:00 UTC"
    private static string Summary(Announcement announcement)
    {
        var parts = new List<string>
        {
            announcement.Severity.ToString().ToLowerInvariant(),
            announcement.GroupIds.Count == 0
                ? "for everyone"
                : $"for group{(announcement.GroupIds.Count == 1 ? string.Empty : "s")} {string.Join(", ", announcement.GroupIds.Select(g => g.ToString(CultureInfo.InvariantCulture)))}",
        };
        if (announcement.Public)
        {
            parts.Add("public");
        }

        parts.Add(announcement.Dismissible ? "can be closed" : "can't be closed");
        parts.Add(announcement.Starts is { } starts ? $"from {Utc(starts)}" : "from now");
        parts.Add(announcement.Ends is { } ends ? $"until {Utc(ends)}" : "until deleted");
        return string.Join("; ", parts);
    }

    private static string Utc(DateTime time) => time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
