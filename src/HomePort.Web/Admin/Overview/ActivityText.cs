using HomePort.Web.Admin.Audit;

namespace HomePort.Web.Admin.Overview;

/// <summary>
/// An audit entry as a short sentence for the Overview ("bob added a tab"). Known actions have their own words; any
/// other <c>area.verb</c> falls back to the verb and area, and anything else to the action key itself.
/// </summary>
internal static class ActivityText
{
    private static readonly Dictionary<string, string> Phrases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["signin.ok"] = "signed in",
        ["signin.oidc"] = "signed in with single sign-on",
        ["signin.recovery-code"] = "signed in with a recovery code",
        ["signin.failed"] = "failed to sign in",
        ["signin.background"] = "changed the sign-in background",
        ["signin.directory-refused"] = "was refused by the directory",
        ["session.revoke"] = "ended a session",
        ["session.revoke-others"] = "signed out their other sessions",
        ["user.password-reset"] = "reset a password",
        ["user.2fa.on"] = "turned on two-factor sign-in",
        ["user.2fa.off"] = "turned off two-factor sign-in",
        ["user.2fa.reset"] = "reset someone's two-factor sign-in",
        ["user.signout-all"] = "signed someone out everywhere",
        ["user.session.revoke"] = "ended someone's session",
        ["user.sso-link"] = "linked a single sign-on account",
        ["oidc.link"] = "linked a single sign-on account",
        ["config.update"] = "changed settings",
        ["homepage.update"] = "changed the homepage",
        ["homepage.reorder"] = "reordered the homepage",
        ["homepage.customca"] = "changed the homepage's custom CA",
        ["gate.proxy"] = "switched the built-in gate",
        ["gate.settings"] = "changed the gate settings",
        ["ldap.ca"] = "changed the directory's CA certificate",
        ["import.organizr"] = "imported from Organizr",
        ["audit.export"] = "exported the audit log",
        ["audit.prune"] = "cleared old audit entries",
        ["audit.retention"] = "changed how long the audit log is kept",
        ["speedtest.clear"] = "cleared the speed test results",
    };

    /// <summary>"bob added a tab"; "Someone failed to sign in" and "HomePort cleared old audit entries" without a user.</summary>
    public static string Describe(string action, string? username)
    {
        var who = username ?? (action.StartsWith("signin.", StringComparison.OrdinalIgnoreCase) ? "Someone" : "HomePort");
        return $"{who} {Phrase(action)}";
    }

    private static string Phrase(string action)
    {
        if (Phrases.TryGetValue(action, out var phrase))
        {
            return phrase;
        }

        var dot = action.LastIndexOf('.');
        var area = dot > 0 ? action[..dot].Replace('.', ' ') : action;
        var verb = dot > 0 ? action[(dot + 1)..].ToLowerInvariant() : string.Empty;
        // A one-word area is a thing ("changed a tab"); a nested one is a settings page ("the homepage plex settings").
        var nested = area.Contains(' ', StringComparison.Ordinal);
        return verb switch
        {
            "create" => $"added a {area}",
            "update" or "settings" => nested || verb == "settings" ? $"changed the {area} settings" : $"changed a {area}",
            "delete" => $"deleted a {area}",
            "reorder" => $"reordered the {Plural(area)}",
            _ when AuditOutcomes.Failed(action) => $"was refused ({action})",
            _ => $"did {action}",
        };
    }

    private static string Plural(string noun) =>
        noun.EndsWith('s') ? noun : noun.EndsWith('y') ? noun[..^1] + "ies" : noun + "s";
}
