using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.HealthChecks;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.HealthChecks;

/// <summary>
/// What the Healthchecks settings page does, testable without a browser. The URL(s), the API key(s) and the certificate
/// options are an admin's (as in the config API); co-admins change the tag filter and how the card looks. The stored
/// keys only go to the addresses they were saved for, with at least as strict a certificate check: changing either
/// needs the keys typed again.
/// </summary>
internal static class HealthChecksAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxApiKeyLength = 1000;

    public const int MaxTagsLength = 500;

    public const string ReenterApiKey = "Enter the API key(s) again when you change the URL or weaken the certificate check.";

    /// <summary>Saves the settings and the API key(s) (<c>***Secure***</c> or null keeps them, empty removes them), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, HealthChecksSettings submitted, string? apiKeys,
        CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<HealthChecksSettings>(HealthChecksSettings.Section, cancellationToken);
        var (next, keys) = Effective(submitted, apiKeys, stored, caller);
        if (ServerKeys.Problem(next.Url, keys) is { } unpaired)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, unpaired);
        }

        if (ServerKeys.KeepsSome(keys))
        {
            var storedKeys = await secrets.GetAsync(HealthChecksSettings.ApiKeySecret, cancellationToken);
            (keys, var problem) = Filled(stored, next, keys!, storedKeys, await secrets.VersionAsync(HealthChecksSettings.ApiKeySecret, cancellationToken));
            if (keys is null)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
            }
        }

        if (Validate(next, keys) is { } invalid)
        {
            return invalid;
        }

        if (KeepsApiKeys(keys) && !MayKeepApiKeys(stored, next) && await secrets.ExistsAsync(HealthChecksSettings.ApiKeySecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterApiKey);
        }

        await settings.SaveAsync(HealthChecksSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(HealthChecksSettings.ApiKeySecret, keys, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", KeepsApiKeys(keys) ? "Healthchecks settings" : "Healthchecks settings and API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call per project. The keys are the ones typed, or the stored ones
    /// while the connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, HealthChecksSettings form, string? apiKeys, CancellationToken cancellationToken)
    {
        try
        {
            var (stored, storedKeys) = await HealthChecksFeed.ReadSavedAsync(services, cancellationToken);
            var (next, keys) = Effective(form, apiKeys, stored, caller);
            if (ServerKeys.Problem(next.Url, keys) is { } unpaired)
            {
                return (false, unpaired);
            }

            if (ServerKeys.KeepsSome(keys))
            {
                var version = await services.GetRequiredService<SecretStore>().VersionAsync(HealthChecksSettings.ApiKeySecret, cancellationToken);
                (keys, var problem) = Filled(stored, next, keys!, storedKeys, version);
                if (keys is null)
                {
                    return (false, problem);
                }
            }

            if (Validate(next, keys) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (KeepsApiKeys(keys))
            {
                if (!MayKeepApiKeys(stored, next) && storedKeys is not null)
                {
                    return (false, ReenterApiKey);
                }

                keys = storedKeys;
            }

            if (HealthChecksFeed.Instances(next, keys) is not { } instances)
            {
                return (false, "Enter the checks URL and one API key for each URL first.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await HealthChecksFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), instances, next.TagList(), timeout.Token);
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok => (true, $"Connected. {reading.Checks.Count} check(s) match."),
                UpstreamOutcome.Refused => (false, "Healthchecks didn't accept the API key."),
                _ => (false, "Healthchecks answered, but not with a list of checks. The URL is the API's checks endpoint, for example https://healthchecks.io/api/v1/checks/."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "Healthchecks couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary><paramref name="submitted"/>, with the stored URL(s), certificate options and keys unless the caller is an admin.</summary>
    internal static (HealthChecksSettings Settings, string? ApiKeys) Effective(HealthChecksSettings submitted, string? apiKeys, HealthChecksSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return (new HealthChecksSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            Tags = string.Join(' ', HealthChecksSettings.SplitTags(submitted.Tags)),
            ShowDesc = submitted.ShowDesc,
            ShowTags = submitted.ShowTags,
            RefreshMs = submitted.RefreshMs,
        }, admin ? apiKeys?.Trim() : null);
    }

    internal static AdminError? Validate(HealthChecksSettings settings, string? apiKeys)
    {
        var urls = HealthChecksSettings.SplitList(settings.Url).ToList();
        if (settings.Url.Length > MaxUrlLength || urls.Count > HealthChecksSettings.MaxInstances || urls.Any(url => !IntegrationServer.TryNormalize(url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Enter up to {HealthChecksSettings.MaxInstances} http or https checks URLs, separated by commas.");
        }

        var tags = HealthChecksSettings.SplitTags(settings.Tags).ToList();
        if (settings.Tags.Length > MaxTagsLength || tags.Count > HealthChecksSettings.MaxTags)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Filter by at most {HealthChecksSettings.MaxTags} tags.");
        }

        if (!KeepsApiKeys(apiKeys) && apiKeys!.Length > 0 &&
            (apiKeys.Length > MaxApiKeyLength || HealthChecksSettings.SplitList(apiKeys).Count() < urls.Count || apiKeys.Any(char.IsControl)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, urls.Count > 1 ? "Enter an API key for each server, or remove the server." : "Enter a valid API key.");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>The keys with the kept ones filled in (<see cref="ServerKeys"/>), or null and why not.</summary>
    private static (string? Keys, string Problem) Filled(HealthChecksSettings saved, HealthChecksSettings next, string keys, string? stored, string? version) =>
        KeysAtPlaces(saved.Url, stored) is not { } savedKeys ? (null, ReenterApiKey) : ServerKeys.Fill(keys, [.. HealthChecksSettings.SplitList(next.Url)], saved.Url, savedKeys, version,
            CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate)), ReenterApiKey);

    /// <summary>
    /// The stored keys, each at its server's place in <paramref name="urls"/> as stored; a server without one has an empty place.
    /// Null when the lists don't pair one to one (an import can leave that): then nobody can say whose key is whose.
    /// </summary>
    internal static IReadOnlyList<string?>? KeysAtPlaces(string urls, string? stored)
    {
        var places = urls.Split(',');
        var keys = (stored ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (keys.Length == places.Count(url => !string.IsNullOrWhiteSpace(url)))
        {
            return ServerKeys.AtPlaces(urls, keys);
        }

        // Or with the same empty places as the URLs.
        return keys.Length == places.Length && !keys.Where((key, i) => key.Length > 0 && string.IsNullOrWhiteSpace(places[i])).Any() ? keys : null;
    }

    internal static bool KeepsApiKeys(string? apiKeys) => SecretStore.KeepsStored(apiKeys);

    /// <summary>The same URLs in the same order and a certificate check at least as strict: where the stored keys may go.</summary>
    internal static bool MayKeepApiKeys(HealthChecksSettings saved, HealthChecksSettings next)
    {
        var before = saved.Urls();
        var after = next.Urls();
        return before.Count == after.Count && before.Zip(after).All(pair => Upstream.SameAddress(pair.First, pair.Second)) &&
            !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
    }
}
