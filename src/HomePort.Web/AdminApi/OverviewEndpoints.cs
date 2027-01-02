using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Overview;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.Settings;
using HomePort.Web.Users;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.AdminApi;

/// <summary>
/// <c>GET /api/admin/v1/overview</c> (what's set up and what's left, the Overview page's checklist and health card) and
/// <c>GET /api/admin/v1/diagnostics</c> (version, storage, trust settings, Admins, recent problems and refusals, for
/// pasting into a chat with <c>?format=text</c>). Both come from HomePort's own data, never from asking other apps, and
/// are built from typed facts, so no secret can reach them.
/// </summary>
internal static class OverviewEndpoints
{
    internal sealed record SetupItem(string Title, string Hint, string Page, bool Done, bool Optional);

    internal sealed record HealthItem(string Label, string Value, string Level, string? Detail);

    internal sealed record Overview(string Version, bool SetupDone, IReadOnlyList<SetupItem> Setup, IReadOnlyList<HealthItem> Health);

    internal sealed record VersionInfo(string Version, string Commit, string Runtime, DateTime Started, long UptimeSeconds);

    internal sealed record StorageInfo(long DatabaseBytes, string? Migration, bool DataFolderWritable, bool KeyRingPresent);

    internal sealed record TrustInfo(bool PublicUrlSet, string? PublicUrl, string? CookieDomain, int TrustedProxyNetworks, bool DefaultTrustedProxies, int FrameAncestors);

    internal sealed record AdminInfo(string Username, string Group, string AuthSource, bool HasPassword, bool TwoFactor, bool Locked, bool Disabled);

    internal sealed record Refusal(string Action, int Count);

    internal sealed record Diagnostics(
        VersionInfo Version, StorageInfo Storage, TrustInfo Trust, string SignInBackend, IReadOnlyList<SetupItem> Setup, IReadOnlyList<HealthItem> Health,
        IReadOnlyList<AdminInfo> Admins, IReadOnlyList<RecentProblems.Problem> RecentProblems, IReadOnlyList<Refusal> RefusalsLastDay);

    public static void MapOverviewEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/overview", OverviewAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("overview")
            .WithTags("Overview")
            .WithSummary("What's set up and what's left: the setup checklist and the health card. Read this first")
            .Produces<Overview>();

        api.MapGet("/diagnostics", DiagnosticsAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("diagnostics")
            .WithTags("Overview")
            .WithSummary("Health, version, configuration summary and recent problems, secrets left out. ?format=text for a chat")
            .Produces<Diagnostics>();
    }

    private static async Task<IResult> OverviewAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var overview = await AdminOverview.LoadAsync(call.Services, call.Caller with { IsScopedToken = false }, withActivity: false, cancellationToken);
        return TypedResults.Ok(new Overview(HomePortVersion.Text, overview.SetupDone, Setup(overview), Health(overview)));
    }

    private static List<SetupItem> Setup(AdminOverview overview) =>
        [.. overview.Setup.Select(step => new SetupItem(step.Title, step.Hint, step.Href, step.Done, step.Optional))];

    private static List<HealthItem> Health(AdminOverview overview) =>
        [.. overview.Health.Select(row => new HealthItem(row.Label, row.Value, row.Level.ToString().ToLowerInvariant(),
            row.Items is { } items ? string.Join("; ", items.Select(item => item.Text)) : row.Detail))];

    private static async Task<IResult> DiagnosticsAsync(AdminCall call, string? format, CancellationToken cancellationToken)
    {
        var report = await BuildAsync(call, cancellationToken);
        return string.Equals(format, "text", StringComparison.OrdinalIgnoreCase)
            ? TypedResults.Text(AsText(report), "text/plain; charset=utf-8")
            : TypedResults.Ok(report);
    }

    internal static async Task<Diagnostics> BuildAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var services = call.Services;
        var db = call.Db;
        var now = call.Now;
        var options = services.GetRequiredService<HomePortOptions>();
        var overview = await AdminOverview.LoadAsync(services, call.Caller with { IsScopedToken = false }, withActivity: false, cancellationToken);
        var started = AdminOverview.Started();
        var databasePath = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var migration = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).LastOrDefault();

        var twoFactor = await UserSignIns.WithTwoFactorAsync(db, cancellationToken);
        var groups = await db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken);
        var admins = await db.Users.AsNoTracking().Where(u => u.GroupId <= GroupLevels.CoAdmin).OrderBy(u => u.GroupId).ThenBy(u => u.Username).ToListAsync(cancellationToken);
        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);

        var since = now.AddDays(-1);
        // Filtered and counted in SQLite: a busy day's sign-ins never come into memory, only the counts.
        var refusals = (await db.AuditLog.AsNoTracking()
                .Where(e => e.Time >= since && (e.Action.StartsWith("signin.") || e.Action.StartsWith("apitoken.") || e.Action.StartsWith("api.") || e.Action.StartsWith("setup.")))
                .Where(Admin.Audit.AuditOutcomes.IsFailure)
                .GroupBy(e => e.Action)
                .Select(group => new Refusal(group.Key, group.Count()))
                .ToListAsync(cancellationToken))
            .OrderByDescending(r => r.Count)
            .ToList();

        return new Diagnostics(
            new VersionInfo(HomePortVersion.Text, HomePortVersion.Commit, RuntimeInformation.FrameworkDescription, started, (long)(now - started).TotalSeconds),
            new StorageInfo(AdminOverview.DatabaseBytes(databasePath), migration, Writable(options.ResolvedDataPath),
                Directory.Exists(Path.Combine(options.ResolvedDataPath, "keys")) && Directory.EnumerateFiles(Path.Combine(options.ResolvedDataPath, "keys"), "*.xml").Any()),
            new TrustInfo(!string.IsNullOrWhiteSpace(options.PublicUrl), Origin(options.PublicUrl),
                string.IsNullOrWhiteSpace(options.CookieDomain) ? null : options.CookieDomain, options.GetTrustedProxyNetworks().Count,
                options.TrustedProxyNetworks.Count == 0, options.FrameAncestors.Count),
            ldap.UsedForSignIn ? $"directory ({ldap.Mode})" : ldap.Damaged ? "the directory settings can't be read" : ldap.Mode == LdapSettings.External ? "directory only, not set up" : "HomePort passwords",
            Setup(overview),
            Health(overview),
            [.. admins.Select(a => new AdminInfo(a.Username, groups.TryGetValue(a.GroupId, out var name) ? name : a.GroupId == GroupLevels.Admin ? "Admin" : "Co-Admin",
                a.AuthSource, !string.IsNullOrEmpty(a.PasswordHash), twoFactor.Contains(a.Id), a.Locked, a.Disabled))],
            services.GetRequiredService<RecentProblems>().Snapshot(),
            refusals);
    }

    /// <summary>Scheme, host and port of the public URL: never user info, a path or a query it may carry.</summary>
    private static string? Origin(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed) ? parsed.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : null;

    private static bool Writable(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, ".write-check-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The report as plain text, for pasting into a chat or an issue.</summary>
    internal static string AsText(Diagnostics report)
    {
        var text = new StringBuilder();
        var c = CultureInfo.InvariantCulture;
        text.AppendLine(c, $"HomePort {report.Version.Version} (build {report.Version.Commit}), {report.Version.Runtime}, up {TimeSpan.FromSeconds(report.Version.UptimeSeconds):d\\.hh\\:mm}");
        text.AppendLine(c, $"Database {report.Storage.DatabaseBytes} bytes, migration {report.Storage.Migration ?? "none"}, data folder writable {YesNo(report.Storage.DataFolderWritable)}, keys present {YesNo(report.Storage.KeyRingPresent)}");
        text.AppendLine(c, $"Public URL {report.Trust.PublicUrl ?? "not set"}, cookie domain {report.Trust.CookieDomain ?? "host-only"}, trusted proxy networks {report.Trust.TrustedProxyNetworks}{(report.Trust.DefaultTrustedProxies ? " (loopback only)" : string.Empty)}, frame ancestors {report.Trust.FrameAncestors}");
        text.AppendLine(c, $"Sign-in: {report.SignInBackend}");
        text.AppendLine("Setup:");
        foreach (var step in report.Setup)
        {
            text.AppendLine(c, $"  [{(step.Done ? "x" : " ")}] {step.Title}{(step.Optional ? " (optional)" : string.Empty)}: {step.Hint} ({step.Page})");
        }

        text.AppendLine("Health:");
        foreach (var row in report.Health)
        {
            text.AppendLine(c, $"  {row.Label}: {row.Value}{(row.Detail is null ? string.Empty : " - " + row.Detail)}{(row.Level == "warn" ? " (!)" : string.Empty)}");
        }

        text.AppendLine("Admins:");
        foreach (var admin in report.Admins)
        {
            text.AppendLine(c, $"  {admin.Username} ({admin.Group}, {admin.AuthSource}): password {YesNo(admin.HasPassword)}, two-factor {YesNo(admin.TwoFactor)}{(admin.Locked ? ", locked" : string.Empty)}{(admin.Disabled ? ", disabled" : string.Empty)}");
        }

        text.AppendLine(c, $"Refusals in the last day: {(report.RefusalsLastDay.Count == 0 ? "none" : string.Join(", ", report.RefusalsLastDay.Select(r => $"{r.Action} x{r.Count}")))}");
        text.AppendLine(c, $"Recent problems ({report.RecentProblems.Count}):");
        foreach (var problem in report.RecentProblems)
        {
            text.AppendLine(c, $"  {problem.Time:yyyy-MM-dd HH:mm:ss}Z {problem.Level} {problem.Category} [{problem.EventId}] {problem.Message}{(problem.Exception is null ? string.Empty : " (" + problem.Exception + ")")}");
        }

        return text.ToString();
    }

    private static string YesNo(bool value) => value ? "yes" : "no";
}
