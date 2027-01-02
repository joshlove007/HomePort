using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Health;

/// <summary>A credential of HomePort's own that's due: an API token about to expire, or a stored key or password a year old.</summary>
/// <param name="Text">The audit line and the alert's subject, for example <c>API token "backup script" expires on 2027-01-05</c>. Never a secret.</param>
/// <param name="Href">The admin page where it's replaced.</param>
/// <param name="Key">Which credential and date it is, so each is reminded of once even when two read the same.</param>
internal sealed record CredentialDue(string Text, string Href, string Key);

/// <summary>Which due credentials have had their reminder; kept as a setting, so audit retention can't bring one back.</summary>
internal sealed class CredentialReminderMemory
{
    public const string Section = "health.credentialReminders";

    /// <summary>Null until first saved.</summary>
    public List<string>? Reminded { get; set; }
}

/// <summary>
/// Reminders for the credentials HomePort itself keeps (docs/deploy.md "Rotating credentials"): API tokens
/// <see cref="TokenWarnDays"/> days before they expire, and stored API keys, tokens and passwords that weren't changed
/// in <see cref="RotateAfterDays"/> days. Single sign-on client secrets and certificates have their own expiry warnings
/// (<see cref="Auth.Oidc.OidcExpiry"/>); people's own secrets (two-factor, Plex links) aren't HomePort's to rotate.
/// </summary>
internal static partial class CredentialReminders
{
    public const int TokenWarnDays = 14;
    public const int RotateAfterDays = 365;

    /// <summary>The audit action of a reminder (<see cref="AuditAlerts"/> raises its alert); written once per credential and date.</summary>
    public const string Action = "credential.due";

    public static Task<IReadOnlyList<CredentialDue>> FindAsync(HomePortDb db, HomepageWidgets widgets, DateTime now, CancellationToken cancellationToken) =>
        FindAsync(db, widgets, now, withUnused: false, cancellationToken);

    // withUnused: also stored secrets a setting reads from a file instead at the moment.
    private static async Task<IReadOnlyList<CredentialDue>> FindAsync(HomePortDb db, HomepageWidgets widgets, DateTime now, bool withUnused, CancellationToken cancellationToken)
    {
        var due = new List<CredentialDue>();
        var tokenLimit = now.AddDays(TokenWarnDays);
        var tokens = await db.ApiTokens.AsNoTracking()
            .Where(t => t.Revoked == null && t.Expires > now && t.Expires <= tokenLimit && t.Kind != ApiToken.KindAgent)
            .OrderBy(t => t.Expires)
            .Select(t => new { t.Id, t.Name, t.Created, t.Expires })
            .ToListAsync(cancellationToken);
        // A token made to last only a few days (a test, a one-off) is meant to end; agent tokens are short by design.
        due.AddRange(tokens.Where(t => t.Expires - t.Created > TimeSpan.FromDays(TokenWarnDays)).Select(t =>
            new CredentialDue($"API token \"{t.Name}\" expires on {Day(t.Expires)}", "/admin/api-tokens", TokenKey(t.Id, t.Expires))));

        var rotateBefore = now.AddDays(-RotateAfterDays);
        var secrets = await db.Secrets.AsNoTracking()
            .Where(s => s.Updated <= rotateBefore)
            .OrderBy(s => s.Updated)
            .Select(s => new { s.Name, s.Updated })
            .ToListAsync(cancellationToken);
        var fromFiles = withUnused ? [] : await ReadFromFilesAsync(db, cancellationToken);
        foreach (var secret in secrets.Where(s => !fromFiles.Contains(s.Name)))
        {
            if (Describe(secret.Name, widgets) is { } stored)
            {
                due.Add(new CredentialDue($"{stored.What} unchanged since {Day(secret.Updated)}", stored.Href, SecretKey(secret.Name, secret.Updated)));
            }
        }

        return due;
    }

    private static string TokenKey(int id, DateTime expires) => string.Create(CultureInfo.InvariantCulture, $"token:{id}:{Day(expires)}");

    private static string SecretKey(string name, DateTime updated) => $"secret:{name}:{Day(updated)}";

    // The keys of every token still in use and every stored secret, as they are now.
    private static async Task<List<string>> ExistingKeysAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken)
    {
        var tokens = await db.ApiTokens.AsNoTracking().Where(t => t.Revoked == null && t.Expires > now).Select(t => new { t.Id, t.Expires }).ToListAsync(cancellationToken);
        var secrets = await db.Secrets.AsNoTracking().Select(s => new { s.Name, s.Updated }).ToListAsync(cancellationToken);
        return [.. tokens.Select(t => TokenKey(t.Id, t.Expires)), .. secrets.Select(s => SecretKey(s.Name, s.Updated))];
    }

    // Settings that can read their credential from a file (file:/run/secrets/...) instead: the file wins, so a row
    // stored before the switch is unused and rotating the file is the admin's own business.
    private static readonly (string Secret, string Section, string FileProperty)[] FileReferences =
    [
        (MailSettings.PasswordSecret, MailSettings.Section, "passwordFile"),
        ("homepage.ship.metricsToken", "homepage.ship", "tokenFile"),
        ("sso.jellyfin.apiKey", "sso.jellyfin", "apiKeyFile"),
        ("sso.seerr.apiKey", "sso.seerr", "apiKeyFile"),
        ("sso.seerr.fallbackPassword", "sso.seerr", "fallbackPasswordFile"),
    ];

    private static async Task<HashSet<string>> ReadFromFilesAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var sections = FileReferences.Select(f => f.Section).Distinct().ToList();
        var saved = await db.Settings.AsNoTracking().Where(s => sections.Contains(s.Name)).ToDictionaryAsync(s => s.Name, s => s.Json, cancellationToken);
        var fromFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (secret, section, property) in FileReferences)
        {
            if (saved.TryGetValue(section, out var json) && ValuesOf(json) is { } values &&
                values[property] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var file) && file.Trim().Length > 0)
            {
                fromFiles.Add(secret);
            }
        }

        return fromFiles;
    }

    // Null for settings that can't be read: nobody knows then, so the stored secret is still reminded of.
    private static System.Text.Json.Nodes.JsonObject? ValuesOf(string json)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes one audit entry for each due credential that hasn't had one, so each is reminded of once
    /// (<see cref="CredentialReminderMemory"/>: a new expiry date or a changed secret is reminded of again). Returns how
    /// many were new.
    /// </summary>
    public static async Task<int> RemindAsync(HomePortDb db, SettingsStore settings, HomepageWidgets widgets, DateTime now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var due = await FindAsync(db, widgets, now, cancellationToken);
        var memory = await settings.GetAsync<CredentialReminderMemory>(CredentialReminderMemory.Section, cancellationToken);
        var reminded = memory.Reminded?.ToHashSet(StringComparer.Ordinal) ??
            await FromAuditAsync(db, await FindAsync(db, widgets, now, withUnused: true, cancellationToken), cancellationToken);
        var fresh = due.Where(d => !reminded.Contains(d.Key)).ToList();
        db.AuditLog.AddRange(fresh.Select(d => new AuditEntry { Time = now, Action = Action, Detail = d.Text }));

        // A reminded credential that drops off the list for a while (its secret read from a file, say) stays remembered
        // while it's still the same one.
        var kept = reminded.Intersect(await ExistingKeysAsync(db, now, cancellationToken));
        await settings.SaveAsync(CredentialReminderMemory.Section, new CredentialReminderMemory { Reminded = [.. kept.Union(due.Select(d => d.Key))] }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return fresh.Count;
    }

    // Before there was a memory, the audit log was it: each entry there stands for one credential.
    private static async Task<HashSet<string>> FromAuditAsync(HomePortDb db, IReadOnlyList<CredentialDue> candidates, CancellationToken cancellationToken)
    {
        var texts = candidates.Select(d => d.Text).ToList();
        var logged = (await db.AuditLog.AsNoTracking()
            .Where(entry => entry.Action == Action && entry.Detail != null && texts.Contains(entry.Detail))
            .Select(entry => entry.Detail!)
            .ToListAsync(cancellationToken))
            .CountBy(text => text, StringComparer.Ordinal)
            .ToDictionary(StringComparer.Ordinal);
        var reminded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (logged.TryGetValue(candidate.Text, out var count) && count > 0)
            {
                logged[candidate.Text] = count - 1;
                reminded.Add(candidate.Key);
            }
        }

        return reminded;
    }

    /// <summary>
    /// What the security alert says about a reminder's audit detail, in HomePort's own words only: a token's name was
    /// typed by someone, so the alert gives just its date; a stored credential's words come from <see cref="Describe"/>.
    /// Null for a detail HomePort didn't write.
    /// </summary>
    public static string? AlertText(string? detail)
    {
        if (detail is null)
        {
            return null;
        }

        if (TokenDue().Match(detail) is { Success: true } token)
        {
            return $"An API token expires on {token.Groups[1].Value}";
        }

        return SecretDue().IsMatch(detail) ? detail : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^API token "".*"" expires on ([0-9]{4}-[0-9]{2}-[0-9]{2})$", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex TokenDue();

    // Describe's phrasing: "The <words> unchanged since <date>", words from HomePort's code and its widget titles.
    [System.Text.RegularExpressions.GeneratedRegex(@"^The [A-Za-z0-9 ().'-]{1,80} unchanged since [0-9]{4}-[0-9]{2}-[0-9]{2}$")]
    private static partial System.Text.RegularExpressions.Regex SecretDue();

    /// <summary>
    /// The stored secrets that are credentials for something else, in words, with the page that replaces them. Null for
    /// the rest: people's own secrets, single sign-on (its own warnings), HomePort's install secret, addresses that
    /// happen to be kept as secrets, and keys an import kept but nothing reads.
    /// </summary>
    internal static (string What, string Href)? Describe(string name, HomepageWidgets widgets)
    {
        var parts = name.Split('.');
        return name switch
        {
            MailSettings.PasswordSecret => ("The email (SMTP) password", "/admin/email"),
            LdapSettings.BindPasswordSecret => ("The directory (LDAP) bind password", "/admin/signin"),
            CompatKeys.ApiKeySecret => ("The Organizr-compatible API key", "/admin/signin"),
            SecurityAlertSettings.WebhookSecretName => ("The security alerts webhook's signing secret", "/admin/security-alerts"),
            SecurityAlertSettings.NtfyTokenName => ("The security alerts ntfy token", "/admin/security-alerts"),
            _ when parts is ["sso", var app, var key] => ($"The {Title(app)} {Words(key)} for app sign-on", "/admin/sso/apps"),
            "homepage.misc.youtubeApiKey" => ("The YouTube API key", "/admin/homepage"),
            _ when parts is ["homepage", var type, var key] && IsCredential(key) && widgets.Find(type) is { } widget =>
                ($"The {widget.Title} card's {Words(key)}", widget.SettingsLink),
            _ when parts is ["homepage", var type, var key] && IsCredential(key) => ($"The {Title(type)} {Words(key)}", "/admin/homepage"),
            _ => null,
        };
    }

    // Not a public key (Stripe's publishable key is meant to be seen).
    private static bool IsCredential(string key) =>
        !key.EndsWith("publicKey", StringComparison.OrdinalIgnoreCase) && (
        key.EndsWith("token", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("password", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("key", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("secret", StringComparison.OrdinalIgnoreCase));

    // apiKey -> "API key", fallbackPassword -> "fallback password", metricsToken -> "metrics token".
    private static string Words(string key) =>
        key.EndsWith("apiKey", StringComparison.OrdinalIgnoreCase) ? "API key"
        : key.EndsWith("clientSecret", StringComparison.OrdinalIgnoreCase) ? "client secret"
        : string.Concat(key.Select((c, i) => char.IsUpper(c) && i > 0 ? " " + char.ToLowerInvariant(c) : c.ToString())).ToLowerInvariant();

    private static string Title(string app) => app.Length == 0 ? app : char.ToUpperInvariant(app[0]) + app[1..];

    private static string Day(DateTime time) => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
