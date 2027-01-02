using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Netdata;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Netdata;

/// <summary>
/// What the Netdata settings page does, testable without a browser. The URL, the certificate options and the custom
/// charts (which decide what HomePort asks Netdata for) are an admin's, as in the config API; co-admins arrange the
/// chart slots and the refresh interval.
/// </summary>
internal static class NetdataAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxCustomLength = 20_000;

    public const int MaxTitleLength = 100;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Saves the settings and all seven slots in one go, and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, TimeProvider time, CurrentUser caller, NetdataSettings submitted, string? customJson,
        IReadOnlyList<NetdataChartSettings> charts, CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<NetdataSettings>(NetdataSettings.Section, cancellationToken);
        var (next, error) = Effective(submitted, customJson, stored, caller);
        if ((error ?? Validate(next!, charts)) is { } invalid)
        {
            return invalid;
        }

        await settings.SaveAsync(NetdataSettings.Section, next!, cancellationToken);
        for (var slot = 1; slot <= NetdataChartSettings.Slots; slot++)
        {
            await settings.SaveAsync(NetdataChartSettings.SectionFor(slot), Clean(charts[slot - 1]), cancellationToken);
        }

        AdminAudit.Add(db, caller, time, "homepage.update", "Netdata settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Queries Netdata with the form (saved or not) for each enabled slot, or the CPU chart when none is enabled. Never
    /// throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, NetdataSettings form, string? customJson, IReadOnlyList<NetdataChartSettings> charts,
        CancellationToken cancellationToken)
    {
        try
        {
            var (stored, _) = await NetdataFeed.ReadSavedAsync(services, cancellationToken);
            var (next, error) = Effective(form, customJson, stored, caller);
            if ((error ?? Validate(next!, charts)) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next!.Server() is not { } server)
            {
                return (false, "Enter Netdata's URL first.");
            }

            var metrics = NetdataFeed.Slots(next, charts).Select(slot => slot.Metric).ToList();
            if (metrics.Count == 0)
            {
                metrics.Add(NetdataMetrics.BuiltIn["cpu"].Metric);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await NetdataFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, metrics, null, timeout.Token);
            var withData = reading.Series.Count(series => series?.Any(value => value is not null) == true);
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok when metrics.TrueForAll(metric => metric is null) => (false, "No enabled chart names data HomePort knows. Pick the data for each chart."),
                UpstreamOutcome.Ok => (withData > 0, $"Connected. {withData} of {metrics.Count} chart(s) returned data."),
                UpstreamOutcome.Refused => (false, "Netdata refused the request. Is it behind a sign-in?"),
                UpstreamOutcome.BadAnswer => (false, "Netdata answered, but not with chart data. Check the URL and the chart names."),
                _ => (false, "Netdata couldn't be reached. Check the URL and the certificate options."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "Netdata couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary>The custom charts as the page shows them: indented JSON, or <c>{}</c> when they can't be read.</summary>
    public static string CustomText(JsonObject custom)
    {
        try
        {
            return custom.ToJsonString(Indented);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return "{}";
        }
    }

    /// <summary>
    /// <paramref name="submitted"/>, with the stored URL, certificate options and custom charts unless the caller is an
    /// admin. An admin's custom charts must be a JSON object whose every entry is a chart HomePort can query, unless
    /// they're the stored ones as the page showed them (<see cref="CustomText"/>): as in the config API, an imported
    /// value HomePort doesn't understand is kept as it is, so the rest of the page can still be saved.
    /// </summary>
    internal static (NetdataSettings? Settings, AdminError? Error) Effective(NetdataSettings submitted, string? customJson, NetdataSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        var custom = stored.Custom;
        if (admin && !Unchanged(customJson, stored.Custom))
        {
            if (ParseCustom(customJson) is not { } parsed)
            {
                return (null, new AdminError(StatusCodes.Status422UnprocessableEntity,
                    "Custom charts must be a JSON object of charts, each with a valid \"chart\" and optional \"dimensions\", \"units\", \"percentage\" and \"max\"."));
            }

            custom = parsed;
        }

        return (new NetdataSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            RefreshMs = submitted.RefreshMs,
            Custom = custom,
        }, null);
    }

    /// <summary>Whether <paramref name="customJson"/> is <paramref name="stored"/> as the page shows it (browsers may change the line breaks).</summary>
    private static bool Unchanged(string? customJson, JsonObject stored)
    {
        static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();
        return customJson is not null && Plain(customJson) == Plain(CustomText(stored));
    }

    /// <summary>The custom charts' JSON (empty is none), or null when it isn't an object of valid charts.</summary>
    internal static JsonObject? ParseCustom(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        if (json.Length > MaxCustomLength)
        {
            return null;
        }

        try
        {
            return SettingsJson.Parse(json) is JsonObject custom && NetdataMetrics.AllValid(custom) ? custom : null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static AdminError? Validate(NetdataSettings settings, IReadOnlyList<NetdataChartSettings> charts)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The Netdata URL must be an http or https address.");
        }

        if (charts.Count != NetdataChartSettings.Slots ||
            charts.Any(c => (c.Title?.Length ?? 0) > MaxTitleLength || (c.Chart?.Length ?? 0) > 50 || (c.Data?.Length ?? 0) > 50 ||
                            (c.Colour?.Length ?? 0) > 20 || (c.Size?.Length ?? 0) > 10))
        {
            return AdminError.Invalid("Chart");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    private static NetdataChartSettings Clean(NetdataChartSettings chart) => new()
    {
        Enabled = chart.Enabled,
        Title = chart.Title?.Trim() ?? string.Empty,
        Chart = chart.Chart?.Trim() ?? string.Empty,
        Data = chart.Data?.Trim() ?? string.Empty,
        Colour = chart.Colour?.Trim() ?? string.Empty,
        Size = chart.Size?.Trim() ?? string.Empty,
        Sm = chart.Sm,
        Md = chart.Md,
        Lg = chart.Lg,
    };
}
