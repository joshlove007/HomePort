using System.Data;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Settings;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Sso;

/// <summary>One line of a connection test on the admin pages.</summary>
internal sealed record SsoCheck(bool Ok, string Text);

/// <summary>
/// The Jellyfin and Seerr admin pages' changes, checked on the server. The settings decide where people's passwords
/// are sent at sign-in and which accounts Quick Connect may approve, so only Admins may change them; Co-Admins can view
/// them, run the tests and use the plugin buttons. An admin page stays open as long as its connection, so every action
/// first re-reads the caller (<see cref="AdminPage.ResolveCallerAsync"/>) in its own scope. Saving also asks the person to
/// confirm it's them, as for the sign-in settings (<see cref="Confirmation"/>); one confirmation does for both cards.
/// </summary>
internal static class SsoAdmin
{
    public const string NotAllowed = "Your session has ended or you may no longer do this. Reload the page.";
    public const string AdminOnly = "Only Admins can change single sign-on into other apps: it decides where people's passwords are sent.";

    /// <summary>What the box that asks to confirm it's you says about them.</summary>
    public const string Why = "These settings decide where people's passwords are sent when they sign in.";

    /// <summary>True when the caller is, right now, an Admin with an active session.</summary>
    public static async Task<bool> IsAdminAsync(IServiceScopeFactory scopes, CurrentUser caller, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await ResolveAsync(scope.ServiceProvider, caller, cancellationToken) is { GroupId: GroupLevels.Admin };
    }

    /// <summary>Runs <paramref name="work"/> in a fresh scope if the caller is still at least a Co-Admin; false when they aren't.</summary>
    public static async Task<bool> RunAsync(IServiceScopeFactory scopes, CurrentUser caller, Func<IServiceProvider, Task> work, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (await ResolveAsync(scope.ServiceProvider, caller, cancellationToken) is null)
        {
            return false;
        }

        await work(scope.ServiceProvider);
        return true;
    }

    public static Task<string?> SaveJellyfinAsync(
        IServiceScopeFactory scopes, CurrentUser caller, JellyfinSsoSettings submitted, string? apiKey, Confirmation confirmation, CancellationToken cancellationToken)
    {
        submitted.Url = submitted.Url.Trim();
        submitted.PublicUrl = submitted.PublicUrl.Trim();
        submitted.ApiKeyFile = submitted.ApiKeyFile.Trim();
        submitted.PluginRepository = string.IsNullOrWhiteSpace(submitted.PluginRepository) ? JellyfinSsoSettings.DefaultPluginRepository : submitted.PluginRepository.Trim();
        var problem = SsoUrls.Problem("The Jellyfin API URL", submitted.Url)
            ?? SsoUrls.Problem("The public Jellyfin URL", submitted.PublicUrl)
            ?? (submitted.CookieMinutes is < 0 or > JellyfinSsoSettings.MaxCookieMinutes
                ? $"The cookie lifetime must be 0 (as long as the HomePort session) to {JellyfinSsoSettings.MaxCookieMinutes} minutes."
                : null)
            ?? (Uri.TryCreate(submitted.PluginRepository, UriKind.Absolute, out var repository) && repository.Scheme == Uri.UriSchemeHttps
                ? null
                : "The plugin repository must be an https:// address: Jellyfin installs code from it.");
        return problem is not null
            ? Task.FromResult<string?>(problem)
            : SaveAndReloadGateAsync(scopes, caller, confirmation, "sso.jellyfin.update", async services =>
            {
                var saved = await services.GetRequiredService<SettingsStore>().GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
                return saved.Damaged ? AdminWrite.Damaged.Message : services.GetRequiredService<SecretFileRule>().ProblemWithChange(saved.ApiKeyFile, submitted.ApiKeyFile)
                    ?? await MovedAsync(services, JellyfinSsoSettings.Section, saved, submitted, cancellationToken, (JellyfinSsoSettings.ApiKeySecret, apiKey, "API key"));
            }, async (services, current) =>
            {
                var store = services.GetRequiredService<SettingsStore>();
                var saved = await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
                // Weaker TLS is audited on its own (no values), for the security alerts.
                SecurityAlerts.TlsChanges.AuditIfWeakened(services.GetRequiredService<HomePortDb>(), current, services.GetRequiredService<TimeProvider>(),
                    JellyfinSsoSettings.Section, saved, submitted);
                await store.SaveAsync(JellyfinSsoSettings.Section, submitted, cancellationToken);
                await services.GetRequiredService<SecretStore>().ApplyAsync(JellyfinSsoSettings.ApiKeySecret, apiKey, cancellationToken);
                return CredentialBindings.AuditWords(JellyfinSsoSettings.Section, saved, submitted);
            }, cancellationToken);
    }

    // The gate knows Jellyfin's host (it hands the session to it, JellyfinHandoff), so it reads the settings again.
    private static async Task<string?> SaveAndReloadGateAsync(
        IServiceScopeFactory scopes, CurrentUser caller, Confirmation confirmation, string action, Func<IServiceProvider, Task<string?>> check,
        Func<IServiceProvider, CurrentUser, Task<string>> save, CancellationToken cancellationToken)
    {
        if (await SaveAsync(scopes, caller, confirmation, action, check, save, cancellationToken) is { } refused)
        {
            return refused;
        }

        await ReloadGateAsync(scopes);
        return null;
    }

    /// <summary>After a save, even if the caller has gone: the gate keeps the old Jellyfin settings until the next change otherwise.</summary>
    public static async Task ReloadGateAsync(IServiceScopeFactory scopes)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Gate.Proxy.GateConfig>().ReloadAsync(CancellationToken.None);
    }

    public static Task<string?> SaveSeerrAsync(
        IServiceScopeFactory scopes, CurrentUser caller, SeerrSsoSettings submitted, string? apiKey, string? fallbackPassword,
        Confirmation confirmation, CancellationToken cancellationToken)
    {
        submitted.Url = submitted.Url.Trim();
        submitted.FallbackUser = submitted.FallbackUser.Trim();
        submitted.ApiKeyFile = submitted.ApiKeyFile.Trim();
        submitted.FallbackPasswordFile = submitted.FallbackPasswordFile.Trim();
        var problem = SsoUrls.Problem("The Seerr URL", submitted.Url)
            ?? (submitted.AuthType is SeerrSsoSettings.AuthAuto or SeerrSsoSettings.AuthLocal or SeerrSsoSettings.AuthJellyfin
                ? null
                : "Choose how HomePort signs people in to Seerr.");
        return problem is not null
            ? Task.FromResult<string?>(problem)
            : SaveAsync(scopes, caller, confirmation, "sso.seerr.update", async services =>
            {
                var saved = await services.GetRequiredService<SettingsStore>().GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
                var files = services.GetRequiredService<SecretFileRule>();
                return saved.Damaged ? AdminWrite.Damaged.Message : files.ProblemWithChange(saved.ApiKeyFile, submitted.ApiKeyFile)
                    ?? files.ProblemWithChange(saved.FallbackPasswordFile, submitted.FallbackPasswordFile)
                    ?? await MovedAsync(services, SeerrSsoSettings.Section, saved, submitted, cancellationToken,
                        (SeerrSsoSettings.ApiKeySecret, apiKey, "API key"), (SeerrSsoSettings.FallbackPasswordSecret, fallbackPassword, "fallback password"));
            }, async (services, current) =>
            {
                var store = services.GetRequiredService<SettingsStore>();
                var saved = await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
                SecurityAlerts.TlsChanges.AuditIfWeakened(services.GetRequiredService<HomePortDb>(), current, services.GetRequiredService<TimeProvider>(),
                    SeerrSsoSettings.Section, saved, submitted);
                await store.SaveAsync(SeerrSsoSettings.Section, submitted, cancellationToken);
                var secrets = services.GetRequiredService<SecretStore>();
                await secrets.ApplyAsync(SeerrSsoSettings.ApiKeySecret, apiKey, cancellationToken);
                await secrets.ApplyAsync(SeerrSsoSettings.FallbackPasswordSecret, fallbackPassword, cancellationToken);
                return CredentialBindings.AuditWords(SeerrSsoSettings.Section, saved, submitted);
            }, cancellationToken);
    }

    /// <summary>
    /// Why the stored credentials can't go along with <paramref name="submitted"/>, or null when they may: as everywhere
    /// (<see cref="CredentialBindings"/>), a key or password only goes to the address it was saved for.
    /// </summary>
    private static async Task<string?> MovedAsync(
        IServiceProvider services, string section, object saved, object submitted, CancellationToken cancellationToken, params (string Name, string? Typed, string Words)[] secrets)
    {
        if (CredentialBindings.NeedsSecretsAgain(section, saved, submitted))
        {
            var store = services.GetRequiredService<SecretStore>();
            foreach (var (name, typed, words) in secrets)
            {
                if (SecretStore.KeepsStored(typed) && await store.ExistsAsync(name, cancellationToken))
                {
                    return $"Enter the {words} again, or clear it: with these changes it would go to another address or with a weaker certificate check.";
                }
            }
        }

        return CredentialBindings.FileProblem(section, saved, submitted);
    }

    /// <summary>What went wrong talking to <paramref name="app"/>, safe to show: no credentials, no URLs with codes.</summary>
    public static string Describe(string app, Exception exception) => exception switch
    {
        IntegrationException integration => integration.Message,
        HttpRequestException http => $"{app} couldn't be reached ({http.HttpRequestError})",
        _ => $"{app} didn't answer in time",
    };

    public static bool IsAppFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is IntegrationException or HttpRequestException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    // BEGIN IMMEDIATE (Serializable on SQLite) before the caller is read, as in AdminWrite: the check, the settings and
    // the secrets are written as one, against the caller as they are at that moment. What check finds wrong with the
    // settings is said before a confirmation code is used up.
    private static async Task<string?> SaveAsync(
        IServiceScopeFactory scopes, CurrentUser caller, Confirmation confirmation, string action, Func<IServiceProvider, Task<string?>> check,
        Func<IServiceProvider, CurrentUser, Task<string>> save, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        using var watch = new RepairWatch(db);
        var current = await ResolveAsync(services, caller, cancellationToken);
        if (current is null)
        {
            return NotAllowed;
        }

        if (current.GroupId != GroupLevels.Admin)
        {
            return AdminOnly;
        }

        if (await check(services) is { } problem)
        {
            return problem;
        }

        if (await confirmation.RequireAsync(AdminCall.ForPage(services, current), ConfirmGroup.Apps, "app-signon-code", cancellationToken) is { } refused)
        {
            return refused.Message;
        }

        var details = await save(services, current);
        AdminAudit.Add(db, current, services.GetRequiredService<TimeProvider>(), action, "Settings saved" + details);
        await db.SaveChangesAsync(cancellationToken);
        await watch.SettleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private static Task<CurrentUser?> ResolveAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        AdminPage.ResolveCallerAsync(
            services.GetRequiredService<HomePortDb>(), caller, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
}
