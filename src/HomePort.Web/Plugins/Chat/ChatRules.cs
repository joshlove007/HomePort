using System.Globalization;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Chat;

/// <summary>A message as the chat page and its stream see it. <see cref="Text"/> is plain text; pages set it as text, never as HTML.</summary>
internal sealed record ChatMessageView(long Id, DateTime Time, string User, int? UserId, string Text);

/// <summary>
/// The Chat plugin's messages: plain text of at most <see cref="MaxLength"/> characters (no markup is ever interpreted:
/// pages encode it), at most <see cref="MessagesPerMinute"/> a minute per person, kept for the retention the settings
/// say. Deleting messages is for Co-Admins and Admins and is audited.
/// </summary>
internal static class ChatRules
{
    public const int MaxLength = 1000;
    public const int MaxLines = 20;
    public const int MessagesPerMinute = 20;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static ChatMessageView View(ChatMessage message) => new(message.Id, message.Time, message.Username, message.UserId, message.Text);

    /// <summary>
    /// The text as stored: line breaks as <c>\n</c>, other control characters and the invisible direction overrides
    /// (which can make text read differently from what it is) dropped, trimmed. Null when nothing is left, it's too
    /// long or has too many lines.
    /// </summary>
    public static string? Clean(string? text)
    {
        if (text is null || text.Length > MaxLength * 2)
        {
            return null;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
        {
            if (c == '\n' || c == '\t' || (!char.IsControl(c) && !IsDirectionControl(c)))
            {
                builder.Append(c);
            }
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length is 0 or > MaxLength || cleaned.Count(c => c == '\n') >= MaxLines ? null : cleaned;
    }

    private static bool IsDirectionControl(char c) => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F';

    /// <summary>The newest messages, oldest first.</summary>
    public static async Task<List<ChatMessage>> RecentAsync(HomePortDb db, ChatSettings settings, CancellationToken cancellationToken)
    {
        var newest = await db.ChatMessages.AsNoTracking().OrderByDescending(m => m.Id).Take(settings.LoadLimit).ToListAsync(cancellationToken);
        newest.Reverse();
        return newest;
    }

    /// <summary>Stores a message from <paramref name="caller"/> and tells open chats. Errors: 422 for an unusable text, 429 over the limit.</summary>
    public static async Task<(ChatMessage? Message, AdminError? Error)> PostAsync(IServiceProvider services, CurrentUser caller, string? text, CancellationToken cancellationToken)
    {
        if (Clean(text) is not { } cleaned)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, $"Write a message of at most {MaxLength} characters and {MaxLines} lines"));
        }

        var limitKey = caller.Id is { } id ? string.Create(CultureInfo.InvariantCulture, $"chat-user:{id}") : "chat-user:api";
        if (!services.GetRequiredService<RequestLimits>().TryHit(limitKey, MessagesPerMinute, Window))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, "That's a lot of messages. Wait a moment"));
        }

        var db = services.GetRequiredService<HomePortDb>();
        var message = new ChatMessage
        {
            Time = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
            UserId = caller.Id,
            Username = await NameOfAsync(db, caller, cancellationToken),
            Text = cleaned,
        };
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            db.ChatMessages.Add(message);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return (null, error);
        }

        services.GetRequiredService<ChatHub>().Publish(new ChatEvent("message", View(message)));
        return (message, null);
    }

    /// <summary>Deletes one message, as part of the change that's already running (an admin page's) or as one of its own.</summary>
    public static async Task<AdminError?> DeleteAsync(IServiceProvider services, CurrentUser caller, long id, CancellationToken cancellationToken)
    {
        if (!caller.Meets(GroupLevels.CoAdmin))
        {
            return AdminError.NotAuthorized;
        }

        var db = services.GetRequiredService<HomePortDb>();
        return db.Database.CurrentTransaction is null ? await AdminWrite.RunAsync(db, RemoveAsync, cancellationToken) : await RemoveAsync();

        async Task<AdminError?> RemoveAsync()
        {
            if (await db.ChatMessages.FirstOrDefaultAsync(m => m.Id == id, cancellationToken) is not { } message)
            {
                return new AdminError(StatusCodes.Status404NotFound, "That message is gone already");
            }

            db.ChatMessages.Remove(message);
            // Never the text: it's someone else's words.
            AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "chat.delete",
                string.Create(CultureInfo.InvariantCulture, $"Chat message {message.Id} by '{message.Username}' from {message.Time:yyyy-MM-dd HH:mm} UTC"));
            await db.SaveChangesAsync(cancellationToken);
            var hub = services.GetRequiredService<ChatHub>();
            db.OnCommit(() => hub.Publish(new ChatEvent("delete", new { id })));
            return null;
        }
    }

    public static async Task<int> ClearAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        // Up to the newest message now: one saved meanwhile has a higher id and stays. Pages drop any message event up
        // to this id that arrives after the clear (a save and its event aren't one step).
        var upTo = await db.ChatMessages.MaxAsync(m => (long?)m.Id, cancellationToken) ?? 0;
        var count = await db.ChatMessages.Where(m => m.Id <= upTo).ExecuteDeleteAsync(cancellationToken);
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "chat.clear", string.Create(CultureInfo.InvariantCulture, $"Chat: {count} message(s) deleted"));
        await db.SaveChangesAsync(cancellationToken);
        services.GetRequiredService<ChatHub>().Publish(new ChatEvent("clear", new { upTo }));
        return count;
    }

    /// <summary>Deletes messages older than the retention, counted from <paramref name="from"/>; returns how many.</summary>
    public static async Task<int> PruneAsync(HomePortDb db, TimeProvider time, ChatSettings settings, DateTime from, CancellationToken cancellationToken)
    {
        if (settings.RetentionDays <= 0)
        {
            return 0;
        }

        var keep = TimeSpan.FromDays(settings.RetentionDays);
        var cutoff = from - keep;
        var undatedUpTo = await UndatedEntries.UpToAsync(db, time, "chat", db.ChatMessages.Where(m => m.Time < UndatedEntries.FirstChat).Select(m => m.Id), from, keep, cancellationToken);
        return await db.ChatMessages.Where(m => m.Time < cutoff && (m.Time >= UndatedEntries.FirstChat || m.Id <= undatedUpTo)).ExecuteDeleteAsync(cancellationToken);
    }

    private static async Task<string> NameOfAsync(HomePortDb db, CurrentUser caller, CancellationToken cancellationToken)
    {
        var name = caller.Id is { } id
            ? await db.Users.Where(u => u.Id == id).Select(u => u.DisplayName ?? u.Username).FirstOrDefaultAsync(cancellationToken)
            : null;
        name = string.IsNullOrWhiteSpace(name) ? caller.Username ?? "Unknown" : name.Trim();
        return name.Length > 100 ? name[..100] : name;
    }
}
