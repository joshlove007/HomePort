using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Components.Admin.Audit;

/// <summary>
/// A gated app's changed fields in an audit entry, in the words its editor on Admin > Gate uses: "MinGroupId" is "Who can
/// open it", "BarStyle (Pill -> TopBar)" is "HomePort bar: Pill → Top bar". The log keeps the field names (the alerts and
/// the import read them); only the audit page shows them in words.
/// </summary>
internal static partial class AuditGateFields
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [nameof(GatedApp.Host)] = "Web address",
        [nameof(GatedApp.BackendUrl)] = "Where the app listens",
        [nameof(GatedApp.AllowLocalBackend)] = "Allow a local backend",
        [nameof(GatedApp.AcceptAnyCertificate)] = "Accept any certificate",
        [nameof(GatedApp.Mode)] = "Sign-in",
        [nameof(GatedApp.MinGroupId)] = "Who gets in",
        [nameof(GatedApp.AllowedUserIds)] = "Also allow these users",
        [nameof(GatedApp.AllowedGroupIds)] = "Also allow these groups",
        [nameof(GatedApp.LanCidrs)] = "LAN networks for this app",
        [nameof(GatedApp.PathPrefixes)] = "Paths that need sign-in",
        [nameof(GatedApp.PathRules)] = "Path rules",
        [nameof(GatedApp.HeaderRules)] = "Header rules",
        [nameof(GatedApp.PreserveHost)] = "Send the public host name to the app",
        [nameof(GatedApp.PassPortalCookies)] = "Pass the Organizr-compatible cookie",
        [nameof(GatedApp.ForwardCookies)] = "Cookies the app gets",
        [nameof(GatedApp.CookieAllowList)] = "Cookie names the app gets",
        [nameof(GatedApp.HostOnlyCookie)] = "Use a cookie of this host only",
        [nameof(GatedApp.Framing)] = "Showing the app in a HomePort tab",
        [nameof(GatedApp.ExtraFrameAncestors)] = "Other sites allowed to embed it",
        [nameof(GatedApp.FixHttpRedirects)] = "Fix http:// redirects to https",
        [nameof(GatedApp.ShowOnStartPage)] = "Show on the start page",
        [nameof(GatedApp.SendIdentityHeaders)] = "Send who's signed in to the app",
        [nameof(GatedApp.InjectBar)] = "Show the HomePort bar",
        [nameof(GatedApp.BarStyle)] = "HomePort bar",
        [nameof(GatedApp.BarOverlapsPage)] = "Make room for it",
        [nameof(GatedApp.TabId)] = "Tab",
        [nameof(GatedApp.PathPrefix)] = "Path",
        [nameof(GatedApp.StripPathPrefix)] = "Strip the prefix",
        [nameof(GatedApp.SameOriginConfirmed)] = "Trusted with HomePort sessions",
        [nameof(GatedApp.ActivityTimeoutSeconds)] = "Idle timeout",
        [nameof(GatedApp.ConnectTimeoutSeconds)] = "Connect timeout",
        [nameof(GatedApp.MaxRequestBodyMegabytes)] = "Upload limit",
        [nameof(GatedApp.Enabled)] = "Enabled",
        [nameof(GatedApp.Maintenance)] = "Maintenance",
        [nameof(GatedApp.MaintenanceMessage)] = "Maintenance message",
        [nameof(GatedApp.Owner)] = "Owner",
        [nameof(GatedApp.OwnerRef)] = "Owner",
    };

    /// <summary>The field names (and "Name (Old -> New)") in <paramref name="text"/>, in words; a tab's name after them stays.</summary>
    public static string Words(string text)
    {
        var tab = text.IndexOf(" (for tab \"", StringComparison.Ordinal);
        var fields = tab < 0 ? text : text[..tab];
        return Field().Replace(fields, match =>
            !Labels.TryGetValue(match.Groups[1].Value, out var label) ? match.Value
            : match.Groups[2].Success ? $"{label}: {Value(match.Groups[1].Value, match.Groups[2].Value)} → {Value(match.Groups[1].Value, match.Groups[3].Value)}"
            : label) + (tab < 0 ? string.Empty : text[tab..]);
    }

    // The values the gate's audit names, as its editor's choices read.
    private static string Value(string field, string value) => field switch
    {
        nameof(GatedApp.Mode) when Enum.TryParse<GateMode>(value, out var mode) => GateSummary.ModeLabel(mode),
        nameof(GatedApp.BarStyle) => value == nameof(GateBarStyle.TopBar) ? "Top bar" : value,
        nameof(GatedApp.Framing) => value switch
        {
            nameof(GateFraming.AllowHomePort) => "Allow HomePort to show it",
            nameof(GateFraming.OnlyHomePort) => "Only HomePort may show it",
            nameof(GateFraming.AppOrHomePort) => "Let the app decide, or else only HomePort",
            _ => "Let the app decide",
        },
        nameof(GatedApp.ForwardCookies) => value == nameof(GateCookieForwarding.OnlyNamed) ? "Only the cookies named" : "All the browser sends",
        _ => value,
    };

    // A field in the list after the app's name ("'host': A, B (X -> Y), C").
    [GeneratedRegex(@"(?<=: |, )([A-Z][A-Za-z]+)(?: \((\w+) -> (\w+)\))?(?=,|;|$)")]
    private static partial Regex Field();
}
