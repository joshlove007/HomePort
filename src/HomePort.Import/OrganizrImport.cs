using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

/// <summary>
/// Imports an Organizr install (docs/spec/compatibility.md §D): reads a snapshot of <c>organizr.db</c> and parses
/// <c>config.php</c>, then upserts groups, users, categories, tabs, bookmarks, homepage widgets, settings and secrets by
/// id, so it can be repeated right before the switch. Everything happens in one transaction: a dry run rolls it back,
/// so its report shows exactly what an apply would do, conflicts included. <paramref name="keepCredentialAddresses"/>
/// keeps a credential HomePort keeps (skipped secrets, or one read from a file) from following an address the import changes, and <paramref name="forgetProviderTrust"/>
/// what an Admin trusted a sign-in provider with. <paramref name="holdBackMappings"/> lets no group mapping count that has to wait for an Admin.
/// <paramref name="serverAddresses"/> and <paramref name="secretAddresses"/> say which addresses HomePort's server calls,
/// for the report's loopback warnings. Saved settings that <paramref name="canRead"/> turns down stay as they are.
/// </summary>
public sealed partial class OrganizrImport(
    HomePortDb db, SecretStore secrets, TimeProvider time, KeepCredentialAddresses keepCredentialAddresses, ForgetProviderTrust forgetProviderTrust, HoldBackMappings holdBackMappings, ServerAddresses serverAddresses, SecretAddresses secretAddresses, CanReadSettings canRead)
{
    /// <summary>Folder under the data path for the database snapshot and uploads; everything in it is temporary.</summary>
    public const string WorkFolderName = "import";

    /// <summary>Settings section with every config key the importer didn't map, kept verbatim (secrets excepted).</summary>
    public const string UnmappedSection = SettingsMap.UnmappedSection;

    /// <summary>Why nothing may be imported now, or null. Asked once the import holds its lock.</summary>
    public Func<CancellationToken, Task<string?>>? Refused { get; set; }

    public Task<ImportReport> DryRunAsync(string databasePath, string configPath, string dataPath, ImportOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(databasePath, configPath, dataPath, options ?? new ImportOptions(), apply: false, cancellationToken);

    public Task<ImportReport> ApplyAsync(string databasePath, string configPath, string dataPath, ImportOptions? options = null, CancellationToken cancellationToken = default) =>
        RunAsync(databasePath, configPath, dataPath, options ?? new ImportOptions(), apply: true, cancellationToken);

    private async Task<ImportReport> RunAsync(string databasePath, string configPath, string dataPath, ImportOptions options, bool apply, CancellationToken cancellationToken)
    {
        var report = new ImportReport { Applied = apply };

        // One import at a time (wizard or command): held until the images are in place.
        using var importLock = AcquireLock(dataPath);
        // Asked while the lock is held: whatever takes it too can't change the answer before this import is done.
        if (Refused is not null && await Refused(cancellationToken) is { } reason)
        {
            throw new ImportException(reason);
        }

        var config = OrganizrConfig.Load(configPath);
        if (string.IsNullOrEmpty(Loose.Text(config.Values.GetValueOrDefault("organizrHash"))) ||
            string.IsNullOrEmpty(Loose.Text(config.Values.GetValueOrDefault("uuid"))))
        {
            throw new ImportException("config.php has no organizrHash or uuid, so it isn't a finished Organizr install's config.");
        }

        var images = new ImageMapper(dataPath, options.WebRoot ?? GuessWebRoot(configPath), options.ImageFiles, report);
        using var snapshot = OrganizrSnapshot.Create(databasePath, Path.Combine(dataPath, WorkFolderName));
        var run = new Run(config, snapshot, images, report, options, time.GetUtcNow().UtcDateTime);
        if (options.SkipSecrets)
        {
            report.Info("Secrets aren't imported, as asked; enter them again in HomePort's settings.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            db.AccountsChangedBy = new(options.ActorUserId, options.ActorUsername);
            run.SsoBefore = await ReadSsoAsync(cancellationToken);
            run.ModeBefore = (await ReadDirectoryAsync(cancellationToken)).Mode;
            var adminsBefore = await AdminsWhoCanSignInAsync(run, await ReadDirectoryAsync(cancellationToken), cancellationToken);
            run.Made = await ReadMadeAsync(run, cancellationToken);
            await ImportGroupsAsync(run, cancellationToken);
            await ImportUsersAsync(run, cancellationToken);
            await ImportSessionsAsync(run, cancellationToken);
            await ImportCategoriesAsync(run, cancellationToken);
            await ImportTabsAsync(run, cancellationToken);
            await ImportBookmarksAsync(run, cancellationToken);
            await ImportInvitesAsync(run, cancellationToken);
            await ImportChatAsync(run, cancellationToken);
            await ImportWidgetsAsync(run, cancellationToken);
            await ImportSettingsAsync(run, cancellationToken);
            await LinkDirectoryAccountsAsync(run, cancellationToken);
            await ImportSecretsAsync(run, cancellationToken);
            await ImportUnmappedAsync(run, cancellationToken);
            ReportUnreadable(run);
            ReportReplaced(run);
            await SaveMadeAsync(run, cancellationToken);
            images.ReportBundledImages();
            await CheckAnAdminRemainsAsync(run, apply, adminsBefore, cancellationToken);
            await ReportJoiningAsync(run, apply, cancellationToken);

            if (apply)
            {
                // Images are staged first and moved into place only after the commit, so a failed apply leaves the
                // images folders exactly as they were (nothing there is ever replaced, see ImageMapper).
                var staging = OwnerOnlyDirectory.Create(Path.Combine(dataPath, WorkFolderName, $"staging-{Guid.NewGuid():N}"));
                try
                {
                    images.Stage(staging);
                    db.AuditLog.Add(new AuditEntry
                    {
                        Time = run.Now,
                        UserId = options.ActorUserId,
                        Username = options.ActorUsername,
                        Action = "import.organizr",
                        Detail = Summary(report),
                    });
                    await db.SaveChangesAsync(cancellationToken);
                    var before = db.AddressesNotTold;
                    await transaction.CommitAsync(cancellationToken);
                    if (db.AddressesNotTold - before is > 0 and var untold)
                    {
                        report.Warn($"{untold} Admin(s) got a new email address without a message to their old one: too many changed at once. The audit log names them all (user.admin-email).");
                    }

                    images.MoveStagedIntoPlace();
                }
                finally
                {
                    OwnerOnlyDirectory.Delete(staging);
                }
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
                if (images.PendingCopies > 0)
                {
                    report.Info($"{images.PendingCopies} image file(s) will be copied into the data folder.");
                }
            }
        }
        finally
        {
            // Rolled-back or committed, the tracked entities must not leak into the caller's next use of the context.
            db.ChangeTracker.Clear();
            db.AccountsChangedBy = null;
        }

        return report;
    }

    /// <summary>
    /// An exclusive lock file in the import folder. The OS releases it if the process dies, so a crash can't leave
    /// imports blocked.
    /// </summary>
    public static FileStream AcquireLock(string dataPath)
    {
        var path = Path.Combine(OwnerOnlyDirectory.Create(Path.Combine(dataPath, WorkFolderName)), LockFileName);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new ImportException("Another import is running. Try again when it has finished.", exception);
        }
    }

    /// <summary>The lock file in the import folder; see <see cref="AcquireLock"/>.</summary>
    public const string LockFileName = ".lock";

    /// <summary>Organizr keeps config.php in <c>&lt;web root&gt;/data/config/</c> (older installs <c>api/config/</c>).</summary>
    internal static string? GuessWebRoot(string configPath)
    {
        var configFolder = Path.GetDirectoryName(Path.GetFullPath(configPath));
        var parent = configFolder is null ? null : Path.GetDirectoryName(configFolder);
        if (parent is null || !string.Equals(Path.GetFileName(configFolder), "config", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parentName = Path.GetFileName(parent);
        return parentName.Equals("data", StringComparison.OrdinalIgnoreCase) || parentName.Equals("api", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(parent)
            : null;
    }

    private static string Summary(ImportReport report)
    {
        var text = string.Join("; ", report.Counts.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.What} {c.Created} new, {c.Updated} updated, {c.Skipped} skipped")));
        return text.Length > 2000 ? text[..2000] : text;
    }

    /// <summary>A display name from Organizr (stored HTML-escaped), trimmed and cut to <paramref name="maxLength"/>; null when empty.</summary>
    private static string? Name(object? raw, int maxLength, string what, ImportReport report)
    {
        var name = WebUtility.HtmlDecode(Loose.Text(raw) ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return null;
        }

        if (name.Length > maxLength)
        {
            report.Warn($"{what} '{name}' is longer than {maxLength} characters and was shortened.");
            name = name[..maxLength].TrimEnd();
        }

        return name;
    }

    /// <summary>
    /// <paramref name="name"/> if it's free, else the first free one of "name (2)", "name (3)", ... (shortened to fit
    /// <paramref name="maxLength"/>). Names of groups, categories and tabs are unique regardless of case.
    /// </summary>
    internal static string UniqueName(string name, int maxLength, Func<string, bool> isTaken)
    {
        if (!isTaken(name))
        {
            return name;
        }

        for (var number = 2; ; number++)
        {
            var suffix = string.Create(CultureInfo.InvariantCulture, $" ({number})");
            var candidate = (name.Length + suffix.Length > maxLength ? name[..(maxLength - suffix.Length)].TrimEnd() : name) + suffix;
            if (!isTaken(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Names compared the way the database does (SQLite NOCASE folds ASCII A-Z only).</summary>
    private static bool SameName(string a, string b) => string.Equals(FoldAscii(a), FoldAscii(b), StringComparison.Ordinal);

    internal static string FoldAscii(string text) => string.Create(text.Length, text, (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            span[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
        }
    });

    private static string? Text(IReadOnlyDictionary<string, object?> row, string column)
    {
        var text = Loose.Text(row.GetValueOrDefault(column))?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static int? Int(IReadOnlyDictionary<string, object?> row, string column) => Loose.Int(row.GetValueOrDefault(column));

    private static bool Flag(IReadOnlyDictionary<string, object?> row, string column) => Loose.Bool(row.GetValueOrDefault(column)) == true;

    private sealed record Run(OrganizrConfig Config, OrganizrSnapshot Snapshot, ImageMapper Images, ImportReport Report, ImportOptions Options, DateTime Now)
    {
        public string OrganizrHash => Loose.Text(Config.Values.GetValueOrDefault("organizrHash"))!;

        /// <summary>The Organizr install's <c>uuid</c>: which installation the rows come from.</summary>
        public string SourceUuid => Loose.Text(Config.Values.GetValueOrDefault("uuid"))!;

        /// <summary>HomePort ids of the users written by this run.</summary>
        public HashSet<int> ImportedUserIds { get; } = [];

        /// <summary>
        /// Organizr user id to HomePort account id, for everyone this install's import has brought over: those written by
        /// this run and the Admin running it, whose account isn't rewritten.
        /// </summary>
        public Dictionary<int, int> People { get; } = [];

        /// <summary>What earlier imports from this install made; this run adds its own.</summary>
        public Made Made { get; set; } = new([], beforeRecord: false);

        /// <summary>Groups made or renamed in HomePort, by level, with Organizr's name for that level (null: it has none).</summary>
        public Dictionary<int, (string Name, string? InOrganizr)> OwnGroups { get; } = [];

        /// <summary>Who this run puts in which of <see cref="OwnGroups"/>, by level.</summary>
        public SortedDictionary<int, List<string>> Joining { get; } = [];

        /// <summary>Organizr category id to HomePort's <see cref="Category.CategoryId"/>.</summary>
        public Dictionary<int, int> Categories { get; } = [];

        /// <summary>Saved settings, homepage cards and secrets this run replaced with something else, by name only.</summary>
        public List<string> ReplacedSettings { get; } = [];

        public List<string> ReplacedCards { get; } = [];

        public List<string> ReplacedSecrets { get; } = [];

        /// <summary>HomePort's single sign-on providers and how passwords were checked, as they were before this run.</summary>
        public Dictionary<string, SsoProvider> SsoBefore { get; set; } = [];

        public string ModeBefore { get; set; } = "internal";

        /// <summary>The directory settings and bind password people signed in with before this run; null when they didn't.</summary>
        public JsonObject? LdapBefore { get; set; }

        public string? BindPasswordBefore { get; set; }

        /// <summary>Secrets bound to an address the import kept (<see cref="KeptAddress"/>): neither replaced nor removed.</summary>
        public HashSet<string> HeldSecrets { get; } = new(StringComparer.Ordinal);

        /// <summary>The import kept HomePort's saved LDAP servers or base DN: another directory than the one Organizr used.</summary>
        public bool KeptOtherDirectory { get; set; }

        /// <summary>Saved settings sections HomePort can't read.</summary>
        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

        /// <summary>Those of them the report has named.</summary>
        public HashSet<string> UnreadableNamed { get; } = new(StringComparer.Ordinal);
    }
}
