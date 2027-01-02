using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>The <c>logbook</c> settings section.</summary>
internal sealed class LogbookSettings
{
    public const string Section = "logbook";

    /// <summary>This install's id in pairing: made once, kept in the database (and so in backups).</summary>
    public string? HomeportId { get; set; }

    /// <summary>How long an approved source may go unheard before HomePort warns (§7.6).</summary>
    public int SilenceMinutes { get; set; } = 60;

    /// <summary>How long Logbook entries are kept.</summary>
    public int RetentionDays { get; set; } = 365;

    public const int MinRetentionDays = 30;

    public const int MaxRetentionDays = 3650;
}

/// <summary>What a sender asks to register (§5.2), already checked.</summary>
internal sealed record SourceRegistration(string Source, string Name, byte[] PublicKey, string SourceUrl);

/// <summary>A refusal of a Logbook route: the status and the stable code of docs/logbook-events.md.</summary>
internal sealed record LogbookRefusal(int Status, string Code, string Title);

/// <summary>Pairing Logbook sources with their tokens and keys (docs/logbook-events.md §5).</summary>
internal static partial class LogbookSources
{
    public const string SourcesPath = "/admin/logbook/sources";

    /// <summary>The token owners that send events; each sends as its own kind.</summary>
    public static bool IsSenderKind(ItemOwner? owner) => owner is ItemOwner.Rigging or ItemOwner.Ship;

    /// <summary>Pending or approved, with a token that still works.</summary>
    public static bool IsLive(LogbookSource source, DateTime now) =>
        source.State != LogbookSourceState.Revoked && source.Token is { Revoked: null } token && token.Expires > now;

    /// <summary>Made on first use under the database write lock, so every answer and page gets the same one.</summary>
    public static async Task<string> HomeportIdAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        var logbook = await settings.GetAsync<LogbookSettings>(LogbookSettings.Section, cancellationToken);
        if (logbook.HomeportId is null)
        {
            logbook.HomeportId = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            await settings.SaveAsync(LogbookSettings.Section, logbook, cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }

        return logbook.HomeportId;
    }

    /// <summary>Whether <paramref name="source"/> has the form <c>&lt;kind&gt;://&lt;install id&gt;</c>.</summary>
    public static bool IsSourceName(string source) => SourceForm().IsMatch(source);

    /// <summary>Strict parsing and the exact forms (§5.2), or null.</summary>
    public static SourceRegistration? Parse(ReadOnlyMemory<byte> body)
    {
        using var document = LogbookJson.Read(body);
        if (document is null ||
            LogbookJson.Members(document.RootElement, ["source", "name", "publicKey", "sourceUrl"]) is not { } members ||
            LogbookJson.Text(members["source"]) is not { } source || !SourceForm().IsMatch(source) ||
            LogbookJson.Text(members["name"]) is not { Length: > 0 } name || name.EnumerateRunes().Count() > 64 ||
            LogbookJson.Text(members["publicKey"]) is not { } keyText || LogbookKeys.ReadPublicKey(keyText) is not { } key ||
            LogbookJson.Text(members["sourceUrl"]) is not { } url || !IsCanonicalUrl(url))
        {
            return null;
        }

        return new SourceRegistration(source, name, key, url);
    }

    /// <summary><c>https://</c>, a DNS name or IPv4 address, and a port only when it isn't 443; nothing else.</summary>
    internal static bool IsCanonicalUrl(string url)
    {
        if (url.Length > 256 || !url.StartsWith("https://", StringComparison.Ordinal))
        {
            return false;
        }

        var host = url["https://".Length..];
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            host = host[..colon];
            if (!PortForm().IsMatch(port) || int.Parse(port, CultureInfo.InvariantCulture) is > 65535 or 443)
            {
                return false;
            }
        }

        if (host.Length is 0 or > 253)
        {
            return false;
        }

        var labels = host.Split('.');
        if (labels[^1].All(char.IsAsciiDigit))
        {
            return labels.Length == 4 && labels.All(label => OctetForm().IsMatch(label) && int.Parse(label, CultureInfo.InvariantCulture) <= 255);
        }

        return labels.All(label => LabelForm().IsMatch(label));
    }

    /// <summary>Steps 6 to 11 of §5.2, in one write-locked transaction. A status of 200 or 201 carries the registration.</summary>
    public static async Task<(int Status, LogbookSource? Source, LogbookRefusal? Refusal)> RegisterAsync(
        AdminCall call, SourceRegistration registration, CancellationToken cancellationToken)
    {
        var kind = ItemOwners.Name(call.OwnerScope!.Value);
        if (!registration.Source.StartsWith(kind + "://", StringComparison.Ordinal))
        {
            return Refused(StatusCodes.Status400BadRequest, "source-mismatch", "The source isn't of the token owner's kind.");
        }

        var db = call.Db;
        var now = call.Now;
        var tokenId = call.Via.TokenId!.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (await SaveCheck.RefusalAsync(db, cancellationToken) is not null)
        {
            return Refused(StatusCodes.Status401Unauthorized, "auth.token-refused", "The token was refused.");
        }

        if (await db.LogbookSources.FirstOrDefaultAsync(s => s.TokenId == tokenId, cancellationToken) is { } own)
        {
            if (own.State == LogbookSourceState.Revoked)
            {
                return Refused(StatusCodes.Status403Forbidden, "source-revoked", "An Admin revoked this source. Pair it again with a new token.");
            }

            return own.Source == registration.Source && own.SourceUrl == registration.SourceUrl && own.RegisteredKey.AsSpan().SequenceEqual(registration.PublicKey)
                ? (StatusCodes.Status200OK, own, null)
                : Refused(StatusCodes.Status409Conflict, "already-registered", "This token already has a registration.");
        }

        var keyId = LogbookKeys.KeyId(registration.PublicKey);
        if (await db.LogbookKeys.AnyAsync(k => k.KeyId == keyId, cancellationToken))
        {
            return Refused(StatusCodes.Status409Conflict, "key-reused", "That key was registered before. Make a new one.");
        }

        var sameSource = await db.LogbookSources.Include(s => s.Token).Where(s => s.Source == registration.Source).ToListAsync(cancellationToken);
        if (sameSource.Any(s => IsLive(s, now)))
        {
            return Refused(StatusCodes.Status409Conflict, "source-taken", "Another live registration has this source. Revoke it first.");
        }

        var source = new LogbookSource
        {
            Source = registration.Source,
            Kind = kind,
            Name = registration.Name,
            SourceUrl = registration.SourceUrl,
            TokenId = tokenId,
            State = LogbookSourceState.Pending,
            RegisteredKey = registration.PublicKey,
            CurrentKey = registration.PublicKey,
            Registered = now,
        };
        db.LogbookSources.Add(source);
        await db.SaveChangesAsync(cancellationToken);
        db.LogbookKeys.Add(new LogbookKey { KeyId = keyId, SourceId = source.Id });
        AdminAudit.Add(call, "logbook.source.register", Describe(source));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (StatusCodes.Status201Created, source, null);
    }

    /// <summary>
    /// An Admin on the source's own page says its words match. Never a token, and only while some security alert channel
    /// is on, since HomePort then delivers that app's alerts.
    /// </summary>
    public static async Task<AdminError?> ApproveAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (PersonOnly(call) is { } refused)
        {
            return refused;
        }

        var source = await call.Db.LogbookSources.Include(s => s.Token).FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (source is not { State: LogbookSourceState.Pending } || !IsLive(source, call.Now))
        {
            return new AdminError(StatusCodes.Status409Conflict, "That source isn't waiting for approval any more.");
        }

        if (!await AlertsCanReachSomeoneAsync(call.Services, cancellationToken))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Set up a security alert channel first: HomePort delivers the app's alerts through it.");
        }

        source.State = LogbookSourceState.Approved;
        source.Approved = call.Now;
        AdminAudit.Add(call, "logbook.source.approve", Describe(source));
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Whether some security alert channel is on and set up (§9): a failing delivery still counts, "Needs setup" doesn't.</summary>
    public static async Task<bool> AlertsCanReachSomeoneAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        (await SecurityAlertStatus.LoadAsync(services, cancellationToken)).Channels
            .Any(channel => channel.Status is AdminStatus.Ok or AdminStatus.Problem);

    /// <summary>Ends the registration; the token keeps working, but every request with it is refused.</summary>
    public static async Task<AdminError?> RevokeAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (PersonOnly(call) is { } refused)
        {
            return refused;
        }

        var source = await call.Db.LogbookSources.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (source is null)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That source is gone.");
        }

        if (source.State != LogbookSourceState.Revoked)
        {
            source.State = LogbookSourceState.Revoked;
            AdminAudit.Add(call, "logbook.source.revoke", Describe(source));
            await call.Db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }

    /// <summary>HomePort's own note that a source ended its registration itself.</summary>
    public const string DisconnectedType = "io.homeport.logbook.source.disconnected.v1";

    /// <summary>The audit entry its security alert is made from (<see cref="SecurityAlerts.AuditAlerts"/>).</summary>
    public const string DisconnectedAction = "logbook.source.disconnect";

    /// <summary>
    /// A token is revoking itself: when it belongs to an approved source, adds a Logbook warning and the audit entry that
    /// raises the alert, for the caller to save with the revocation. A source an Admin already revoked, or never approved,
    /// wasn't connected any more or yet.
    /// </summary>
    public static async Task NoteDisconnectedAsync(AdminCall call, int tokenId, DateTime now, CancellationToken cancellationToken)
    {
        if (await call.Db.LogbookSources.FirstOrDefaultAsync(s => s.TokenId == tokenId && s.State == LogbookSourceState.Approved, cancellationToken) is not { } source)
        {
            return;
        }

        call.Db.LogbookEntries.Add(LogbookRotation.Note(source.Source, DisconnectedType, "warning", now,
            new { note = LogbookNotifier.AppName(source.Kind) + " disconnected itself" }));
        AdminAudit.Add(call, DisconnectedAction, Describe(source));
    }

    /// <summary>An Admin sets how long a source may go unheard before the warning.</summary>
    public static async Task<AdminError?> SetSilenceAsync(IServiceProvider services, CurrentUser caller, int minutes,
        Func<CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken)
    {
        if (caller is not { GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin does that.");
        }

        if (minutes is < 20 or > 10_080)
        {
            return new AdminError(StatusCodes.Status400BadRequest, "Choose between 20 minutes and 7 days; heartbeats come every 15 minutes.");
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var logbook = await settings.GetAsync<LogbookSettings>(LogbookSettings.Section, cancellationToken);
        if (minutes > logbook.SilenceMinutes && await confirm(cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        logbook.SilenceMinutes = minutes;
        await settings.SaveAsync(LogbookSettings.Section, logbook, cancellationToken);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "logbook.settings", $"Silence warning after {minutes} minutes");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>An Admin sets how long Logbook entries are kept.</summary>
    public static async Task<AdminError?> SetRetentionAsync(IServiceProvider services, CurrentUser caller, int days,
        Func<CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken)
    {
        if (caller is not { GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin does that.");
        }

        if (days is < LogbookSettings.MinRetentionDays or > LogbookSettings.MaxRetentionDays)
        {
            return new AdminError(StatusCodes.Status400BadRequest, $"Choose between {LogbookSettings.MinRetentionDays} and {LogbookSettings.MaxRetentionDays} days.");
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var logbook = await settings.GetAsync<LogbookSettings>(LogbookSettings.Section, cancellationToken);
        if (logbook.RetentionDays == days)
        {
            return null;
        }

        if (days < logbook.RetentionDays && await confirm(cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "logbook.settings", $"Entries kept for {logbook.RetentionDays} to {days} days");
        logbook.RetentionDays = days;
        await settings.SaveAsync(LogbookSettings.Section, logbook, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static AdminError? PersonOnly(AdminCall call) =>
        call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { GroupId: GroupLevels.Admin, IsScopedToken: false }
            ? new AdminError(StatusCodes.Status403Forbidden, "Only an Admin does that, on the Logbook sources pages.")
            : null;

    private static (int, LogbookSource?, LogbookRefusal?) Refused(int status, string code, string title) =>
        (status, null, new LogbookRefusal(status, code, title));

    private static string Describe(LogbookSource source) => AdminAudit.Describe("Logbook source", source.Id, source.Source);

    [GeneratedRegex("^[a-z]{1,16}://[0-9a-f]{32}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceForm();

    [GeneratedRegex("^[1-9][0-9]{0,4}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PortForm();

    [GeneratedRegex("^(0|[1-9][0-9]{0,2})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OctetForm();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LabelForm();
}
