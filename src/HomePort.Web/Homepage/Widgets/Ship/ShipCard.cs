using System.Globalization;
using HomePort.Integrations;
using HomePort.Integrations.Ship;

namespace HomePort.Web.Homepage.Widgets.Ship;

/// <summary>
/// The card's JSON: the broker's state, active sessions and today's sign-ins and password resets, each left out when
/// SHIP didn't send it. Never the token, the URL HomePort reads from (unless it's the link) or anything SHIP wrote
/// beyond the numbers.
/// </summary>
internal static class ShipCard
{
    /// <summary>
    /// The card for <paramref name="reading"/> taken at <paramref name="now"/>. No answer at all is thrown, so the card
    /// shows the homepage's own neutral "SHIP couldn't be reached." (502) with Retry. <paramref name="showHints"/>: say how to fix a
    /// problem (Co-Admins and up; everyone else only sees what's wrong).
    /// </summary>
    public static object Build(ShipReading reading, ShipSettings settings, Dock.DockApps docks, DateTimeOffset now, TimeZoneInfo zone, bool showHints)
    {
        if (reading.Outcome == ShipOutcome.Unreachable)
        {
            throw new HttpRequestException("SHIP couldn't be reached.");
        }

        var link = docks.Outside(Link(settings));
        if (reading.Metrics is not { } metrics)
        {
            var (title, hint, error) = Problem(reading.Outcome);
            // With metrics off or no token, SHIP's readiness check can still say whether its broker is connected. The
            // card has nothing to show, so it says so (failure: the header and the admin Overview don't call it fine),
            // but explains why in its own words instead of the homepage's generic problem panel.
            return new
            {
                ok = false,
                failure = reading.Outcome == ShipOutcome.Refused ? HomepageCardFailure.Credentials : HomepageCardFailure.Settings,
                failureExplained = true,
                broker = BrokerText(reading.BrokerReady),
                brokerUp = reading.BrokerReady == true,
                brokerDown = reading.BrokerReady == false,
                brokerSymbol = BrokerSymbol(reading.BrokerReady),
                stateTitle = title,
                stateHint = showHints ? hint : null,
                stateError = error,
                link,
            };
        }

        var lines = new List<object>();
        if (metrics.ActiveSessions is { } sessions)
        {
            lines.Add(new { label = "Active sessions", value = Number(sessions) });
        }

        if (reading.SignIns is { } signIns)
        {
            lines.Add(new { label = "Sign-ins " + Period(signIns, now, zone), value = Number(signIns.Count) });
        }

        if (reading.PasswordResets is { } resets)
        {
            lines.Add(new { label = "Password resets " + Period(resets, now, zone), value = Number(resets.Count) });
        }

        var restarted = reading.SignIns?.Restarted == true || reading.PasswordResets?.Restarted == true;
        return new
        {
            ok = true,
            broker = BrokerText(metrics.BrokerConnected),
            brokerUp = metrics.BrokerConnected == true,
            brokerDown = metrics.BrokerConnected == false,
            brokerSymbol = BrokerSymbol(metrics.BrokerConnected),
            lines,
            restarted = restarted ? "SHIP restarted while HomePort was counting, so a few sign-ins or resets may be missing." : null,
            empty = lines.Count == 0 && metrics.BrokerConnected is null,
            link,
        };
    }

    private static string? BrokerText(bool? connected) => connected switch { true => "Broker connected", false => "Broker disconnected", null => null };

    private static string BrokerSymbol(bool? connected) => connected == true ? "✓" : "✕";

    /// <summary>"today", "since 14:02" or "since yesterday 23:40", in HomePort's time zone.</summary>
    internal static string Period(ShipCount count, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (count.Since is not { } since)
        {
            return "today";
        }

        var local = TimeZoneInfo.ConvertTime(since, zone);
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return local.Date == TimeZoneInfo.ConvertTime(now, zone).Date ? "since " + time : "since yesterday " + time;
    }

    /// <summary>The title, the hint and whether it needs someone to act (red) rather than being a setup step.</summary>
    internal static (string Title, string Hint, bool Error) Problem(ShipOutcome outcome) => outcome switch
    {
        ShipOutcome.Refused => ("SHIP refused the metrics token",
            "Check that the token in HomePort's SHIP settings is the one in SHIP's ship_metrics_token secret (or Ship__Metrics__TokenFile).", true),
        ShipOutcome.TokenMissing => ("SHIP needs a metrics token",
            "Add the token from SHIP's ship_metrics_token secret (or Ship__Metrics__TokenFile) in HomePort's SHIP settings. Allowed networks don't work through a proxy.", false),
        ShipOutcome.MetricsOff => ("Turn on metrics in SHIP",
            "Set Ship__Metrics__Enabled=true and give SHIP a token (the ship_metrics_token Docker secret or Ship__Metrics__TokenFile), then restart SHIP.", false),
        ShipOutcome.TokenUnusable => ("HomePort can't use the metrics token",
            "Check the token file named in HomePort's SHIP settings, or enter the token again.", true),
        _ => ("That address isn't SHIP's metrics",
            "Something answered, but not with SHIP's metrics. Check the URL in HomePort's SHIP settings.", false),
    };

    /// <summary>The link to SHIP when it's switched on: the link address, or SHIP's URL.</summary>
    private static string? Link(ShipSettings settings)
    {
        if (!settings.ShowLink)
        {
            return null;
        }

        var link = settings.LinkUrl.Trim();
        if (link.Length > 0)
        {
            return ShipAdmin.IsLinkUrl(link) ? link : null;
        }

        return IntegrationServer.TryNormalize(settings.Url, out var uri) ? uri.AbsoluteUri : null;
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
