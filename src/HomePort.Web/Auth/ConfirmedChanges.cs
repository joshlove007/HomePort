namespace HomePort.Web.Auth;

/// <summary>One thing that asks the person to confirm it's them, in words for Admins, and the pages and routes it's done with.</summary>
internal sealed record ConfirmedChange(string What, params string[] Routes);

/// <summary>
/// Everything that asks an Admin to confirm it's them, as Admin &gt; Sign-in lists it. A test holds the routes against the ones
/// there are, so a new page or route that asks can't be left out (docs/sso.md "What else asks for it" says more on each).
/// </summary>
internal static class ConfirmedChanges
{
    /// <summary>These take a second step while <see cref="StepUpSettings.Required"/> is on; a password alone doesn't do.</summary>
    public static IReadOnlyList<ConfirmedChange> SecondStep { get; } =
    [
        new("Approving a High-risk plan", "PAGE /admin/plans/{Id}"),
        new("API tokens that may do a lot: admin:high, certificates:write, signin:write, never expiring, Apply without approval", "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}"),
        new("HomePort's address, https and certificates", "PAGE /admin/address", "PAGE /admin/gate/https", "PAGE /admin/gate/certificates"),
    ];

    /// <summary>These always ask, for the strongest thing the person has.</summary>
    public static IReadOnlyList<ConfirmedChange> Always { get; } =
    [
        new("Loosening the settings on this card, how passwords are checked, the directory, how long sessions last, where the sign-in page's links lead, and a new Organizr API key",
            "PAGE /admin/signin", "PUT /api/v2/config", "PATCH /api/admin/v1/settings/sign-in", "PATCH /api/admin/v1/settings/directory"),
        new("Directory groups that make people Admins or Co-Admins, or let more people sign in", "PAGE /admin/signin/directory-groups", "PATCH /api/admin/v1/settings/directory-groups"),
        new("Single sign-on: its providers, who it lets in, and following SHIP", "PAGE /admin/oidc", "PAGE /admin/oidc/{Provider}", "PAGE /admin/oidc/ship/setup", "PAGE /admin/oidc/ship/people",
            "PATCH /api/admin/v1/settings/single-sign-on", "PATCH /api/admin/v1/settings/single-sign-on/{provider}"),
        new("The Local account, its recovery codes included", "PAGE /admin/oidc/ship/local-account"),
        new("Making someone an Admin or Co-Admin, and an Admin's or Co-Admin's name, email addresses, password, two-factor sign-in and linked sign-ins",
            "PAGE /admin/users", "POST /admin/users/{id:int}/reset-2fa", "POST /api/admin/v1/users", "PATCH /api/admin/v1/users/{id:int}", "PUT /api/admin/v1/users/{id:int}/password",
            "POST /api/admin/v1/users/{id:int}/reset-2fa", "POST /api/v2/users", "PUT /api/v2/users/{id:int}"),
        new("An Admin group as the one new accounts start in", "PAGE /admin/groups", "PATCH /api/admin/v1/groups/{id:int}", "PUT /api/v2/groups/{id:int}"),
        new("Recovery and sign-up that let more people do something", "PAGE /admin/recovery", "PATCH /api/admin/v1/settings/recovery"),
        new("User attributes", "PAGE /admin/profiles", "PAGE /admin/user-attributes"),
        new("Every other API token: making it, extending it, or giving it more", "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}"),
        new("App sign-on for Jellyfin and Seerr", "PAGE /admin/sso/apps", "PAGE /admin/sso/jellyfin", "PAGE /admin/sso/seerr"),
        new("Where gate apps lead and what HomePort sends them, more networks that count as the LAN, and forward auth",
            "PAGE /admin/gate", "PATCH /api/admin/v1/gate/apps/{id:int}", "POST /api/admin/v1/gate/import", "PUT /api/admin/v1/gate/settings", "PAGE /admin/forward-auth"),
        new("A tab that leads to a new site, connecting an app, and other sites the portal may show in a frame",
            "PAGE /admin/tabs", "PAGE /admin/tabs/import", "POST /api/admin/v1/tabs", "PATCH /api/admin/v1/tabs/{id:int}", "PUT /api/admin/v1/tabs/by-name/{name}",
            "POST /api/v2/tabs", "PUT /api/v2/tabs/{id:int}", "PAGE /admin/portal", "PATCH /api/admin/v1/settings/portal"),
        new("Where HomePort reads SHIP's metrics, and with which token", "PAGE /admin/homepage/ship"),
        new("The email server, and a CA certificate for the homepage apps", "PAGE /admin/email", "PATCH /api/admin/v1/settings/mail", "PAGE /admin/homepage", "POST /api/v2/certificate/custom"),
        new("Importing from Organizr, downloading or restoring a backup, and making an export", "PAGE /admin/import", "PAGE /admin/backups"),
        new("Keeping the audit log or the Logbook for a shorter time, turning off a security alert, or sending alerts somewhere else",
            "PAGE /admin/audit", "PAGE /admin/security-alerts", "PATCH /api/admin/v1/settings/security-alerts", "PAGE /admin/logbook/sources"),
    ];

    /// <summary>What everybody confirms on their own account page.</summary>
    public static ConfirmedChange OwnAccount { get; } =
        new("Your own account: setting up two-factor sign-in, new recovery codes, and linking or unlinking a sign-in",
            "PAGE /account/security", "POST /account/security/sign-ins/link", "POST /account/security/sign-ins/unlink");
}
