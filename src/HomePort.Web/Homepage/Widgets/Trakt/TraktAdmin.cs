using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Trakt;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>What the Trakt settings page submits; <see cref="ClientSecret"/> is <c>***Secure***</c> when left as it was.</summary>
internal sealed record TraktForm(string? ClientId, string? ClientSecret, int PastDays, int FutureDays);

/// <summary>
/// The Trakt settings page's rules, testable without a browser. The client id and secret, the linked account and the
/// connection test are an admin's; co-admins change the card's window. Each action re-reads the caller first.
/// Trakt is always <c>api.trakt.tv</c>, so the secret can't be sent anywhere else and needs no re-entry rule.
/// </summary>
internal static class TraktAdmin
{
    public const int MaxClientIdLength = 200;

    public const string OnlyAdmins = "Only admins can change the Trakt app or the linked account, or test it.";

    public static TraktForm FormOf(TraktSettings settings, bool hasSecret) =>
        new(settings.ClientId, hasSecret ? SecretStore.Masked : string.Empty, settings.PastDays, settings.FutureDays);

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, TraktForm form, CancellationToken cancellationToken)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        if (Validate(form, admin) is { } invalid)
        {
            return invalid;
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(TraktSettings.Section, cancellationToken);
        var secretChanged = admin && !SecretStore.KeepsStored(form.ClientSecret);
        if (admin)
        {
            section["clientId"] = form.ClientId?.Trim() ?? string.Empty;
        }

        section["pastDays"] = form.PastDays;
        section["futureDays"] = form.FutureDays;
        await settings.SaveAsync(TraktSettings.Section, section, cancellationToken);
        if (secretChanged)
        {
            await services.GetRequiredService<SecretStore>().ApplyAsync(TraktSettings.ClientSecretSecret, form.ClientSecret?.Trim(), cancellationToken);
        }

        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update", secretChanged ? "Trakt settings and client secret" : "Trakt settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Forgets the linked account: its tokens and their expiry. Admins only.</summary>
    public static async Task<AdminError?> UnlinkAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, OnlyAdmins);
        }

        var secrets = services.GetRequiredService<SecretStore>();
        await secrets.RemoveAsync(TraktSettings.AccessTokenSecret, cancellationToken);
        await secrets.RemoveAsync(TraktSettings.RefreshTokenSecret, cancellationToken);
        var settings = services.GetRequiredService<SettingsStore>();
        var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(TraktSettings.Section, cancellationToken);
        section["accessTokenExpires"] = string.Empty;
        await settings.SaveAsync(TraktSettings.Section, section, cancellationToken);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update", "Trakt account unlinked");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Admin only: asks Trakt who the linked account is, renewing its tokens first if they run out. A message for
    /// people (the account's user name, or what went wrong), never an exception's text.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser opener, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var caller = await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), opener, now, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : OnlyAdmins);
        }

        var saved = await TraktFeed.ReadSavedAsync(services, cancellationToken);
        if (TraktFeed.MissingSetting(saved) is { } missing)
        {
            return (false, missing == "traktClientId" ? "Enter the Trakt app's client id and secret first." : "Connect a Trakt account first.");
        }

        try
        {
            var clients = services.GetRequiredService<IntegrationClients>();
            var keeper = services.GetRequiredService<TraktTokenKeeper>();
            var client = clients.Create<TraktClient>(TraktFeed.ClientName, TraktFeed.Server);
            var token = await keeper.AccessTokenAsync(clients, saved, refused: false, cancellationToken);
            var answer = token is null ? null : await client.GetUserSettingsAsync(saved.Settings.ClientId.Trim(), token, cancellationToken);
            if (answer is null || answer.IsRejected)
            {
                token = await keeper.AccessTokenAsync(clients, saved, refused: true, cancellationToken);
                answer = token is null ? null : await client.GetUserSettingsAsync(saved.Settings.ClientId.Trim(), token, cancellationToken);
            }

            if (answer is null || answer.IsRejected)
            {
                return (false, "Trakt didn't accept the linked account. Connect it again.");
            }

            return answer.Body is { } body && UserName(body) is { } name
                ? (true, $"Connected to Trakt as {name}.")
                : (false, "Trakt answered, but not as its API does. Try again later.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "Trakt couldn't be reached. Try again later.");
        }
    }

    internal static AdminError? Validate(TraktForm form, bool admin)
    {
        var clientId = form.ClientId?.Trim() ?? string.Empty;
        if (admin && (clientId.Length > MaxClientIdLength || (clientId.Length > 0 && !TraktClient.IsUsable(clientId))))
        {
            return AdminError.Invalid("client id");
        }

        if (admin && !SecretStore.KeepsStored(form.ClientSecret) && form.ClientSecret.Trim() is { Length: > 0 } secret && !TraktClient.IsUsable(secret))
        {
            return AdminError.Invalid("client secret");
        }

        return form.PastDays is < 0 or > TraktSettings.MaxDays || form.FutureDays is < 0 or > TraktSettings.MaxDays
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"The Trakt calendar covers 0 to {TraktSettings.MaxDays} days either way.")
            : null;
    }

    /// <summary><c>users/settings</c>: <c>{"user": {"username": ...}}</c>.</summary>
    private static string? UserName(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
        user.TryGetProperty("username", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 and <= 100 } text
            ? text
            : null;
}
