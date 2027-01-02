namespace HomePort.Web.Auth;

/// <summary>A kind of sensitive action with its own choice in "Confirm it's you" (<see cref="StepUpSettings"/>). Every check names one.</summary>
internal enum ConfirmGroup
{
    SignIn,
    People,
    Tokens,
    StrongTokens,
    Addresses,
    AppAccess,
    Apps,
    Mail,
    Backups,
    Plans,
}

/// <summary>When a group asks, from weak to strong.</summary>
internal enum ConfirmChoice
{
    Never,

    /// <summary>Once in the setting's hours, for all of these groups together.</summary>
    Follow,

    /// <summary>Before each action.</summary>
    EveryTime,
}

/// <summary>What a change takes to confirm.</summary>
internal enum ConfirmNeed
{
    Any,

    /// <summary>Not a password or a plain sign-in alone, while <see cref="StepUpSettings.Required"/> is on.</summary>
    SecondStep,

    /// <summary>Not a recovery code: one that was found would be worth ten new ones.</summary>
    NoRecoveryCode,
}

/// <summary>What a refusal that only means "confirm it's you first" asks for, so a page can (<c>ConfirmBox</c>).</summary>
/// <param name="JustNow">With nothing to confirm with, a sign-in just now does, while <see cref="StepUpSettings.Required"/> is off.</param>
internal sealed record ConfirmAsk(ConfirmGroup Group, ConfirmNeed Need, bool JustNow = false)
{
    /// <summary>What exactly this change does, in the change's own words, when it can say. The box shows it.</summary>
    public string? Why { get; set; }

    /// <summary>What the box says: that, and <paramref name="page"/>'s own words unless those are about something else.</summary>
    public string? Words(string? page) => Why is null ? page : Group == ConfirmGroup.AppAccess || page is null ? Why : $"{Why} {page}";
}

/// <summary>One thing that asks the person to confirm it's them, in words for Admins, and the pages and routes it's done with.</summary>
internal sealed record ConfirmedChange(string What, params string[] Routes);

/// <summary>A <see cref="ConfirmGroup"/> as Admin &gt; Sign-in shows it, with what it covers.</summary>
internal sealed record ConfirmedGroup(ConfirmGroup Group, string Title, ConfirmChoice Default, IReadOnlyList<ConfirmedChange> Changes);

/// <summary>
/// Everything that asks an Admin to confirm it's them, by group, as Admin &gt; Sign-in lists it. A test holds the routes against
/// the ones there are, so a new page or route that asks can't be left out (docs/sso.md "What asks" says more on each).
/// </summary>
internal static class ConfirmedChanges
{
    public static IReadOnlyList<ConfirmedGroup> Groups { get; } =
    [
        new(ConfirmGroup.SignIn, "Sign-in settings", ConfirmChoice.Follow,
            [
                new("Loosening how passwords are checked, the directory, how long sessions last, where the sign-in page's links lead, and a new Organizr API key",
                    "PAGE /admin/signin", "PUT /api/v2/config", "PATCH /api/admin/v1/settings/sign-in", "PATCH /api/admin/v1/settings/directory"),
                new("Directory groups that make people Admins or Co-Admins, or let more people sign in", "PAGE /admin/signin/directory-groups", "PATCH /api/admin/v1/settings/directory-groups"),
                new("Single sign-on: its providers, who it lets in, and following SHIP", "PAGE /admin/oidc", "PAGE /admin/oidc/{Provider}", "PAGE /admin/oidc/ship/setup", "PAGE /admin/oidc/ship/people",
                    "PATCH /api/admin/v1/settings/single-sign-on", "PATCH /api/admin/v1/settings/single-sign-on/{provider}"),
                new("Recovery and sign-up that let more people do something", "PAGE /admin/recovery", "PATCH /api/admin/v1/settings/recovery"),
            ]),
        new(ConfirmGroup.People, "People and Admin accounts", ConfirmChoice.Follow,
            [
                new("Making someone an Admin or Co-Admin, and an Admin's or Co-Admin's name, email addresses, password, two-factor sign-in and linked sign-ins",
                    "PAGE /admin/users", "POST /admin/users/{id:int}/reset-2fa", "POST /api/admin/v1/users", "PATCH /api/admin/v1/users/{id:int}", "PUT /api/admin/v1/users/{id:int}/password",
                    "POST /api/admin/v1/users/{id:int}/reset-2fa", "POST /api/v2/users", "PUT /api/v2/users/{id:int}"),
                new("Taking an Admin's or Co-Admin's level away, locking, disabling or deleting them or letting them back in, and ending their sessions",
                    "PAGE /admin/users", "PAGE /admin/users/{UserId:int}/sessions", "PATCH /api/admin/v1/users/{id:int}", "DELETE /api/admin/v1/users/{id:int}",
                    "DELETE /api/admin/v1/users/{id:int}/sessions", "PUT /api/v2/users/{id:int}", "DELETE /api/v2/users/{id:int}"),
                new("An Admin group as the one new accounts start in", "PAGE /admin/groups", "PATCH /api/admin/v1/groups/{id:int}", "PUT /api/v2/groups/{id:int}"),
                new("User attributes", "PAGE /admin/profiles", "PAGE /admin/user-attributes"),
                new("The Local account, its recovery codes included", "PAGE /admin/oidc/ship/local-account"),
            ]),
        new(ConfirmGroup.Tokens, "API tokens", ConfirmChoice.Follow,
            [
                new("Making an API token, extending one, or giving it more", "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}"),
            ]),
        new(ConfirmGroup.StrongTokens, "API tokens that may do a lot", ConfirmChoice.EveryTime,
            [
                new("admin:high, certificates:write, signin:write, address:write, never expiring, and Apply without approval", "PAGE /admin/api-tokens", "PAGE /admin/api-tokens/{Id:int}"),
            ]),
        new(ConfirmGroup.Addresses, "Addresses, certificates and the gate", ConfirmChoice.Follow,
            [
                new("HomePort's address, https and certificates", "PAGE /admin/address", "PAGE /admin/gate/https", "PAGE /admin/gate/certificates"),
                new("Keeping an address change that a script is trying", "POST /admin/address/confirm"),
                new("Where gate apps lead and what HomePort sends them, more networks that count as the LAN, and forward auth",
                    "PAGE /admin/gate", "PATCH /api/admin/v1/gate/apps/{id:int}", "POST /api/admin/v1/gate/import", "PUT /api/admin/v1/gate/settings", "PAGE /admin/forward-auth"),
            ]),
        new(ConfirmGroup.AppAccess, "Who opens an app without signing in", ConfirmChoice.Follow,
            [
                new("Making a gate app or some of its paths less strict: opening it without signing in, letting in people away from home where only home did, and more LAN networks of its own",
                    "PAGE /admin/gate", "PAGE /admin/tabs", "PATCH /api/admin/v1/gate/apps/{id:int}", "POST /api/admin/v1/gate/import"),
            ]),
        new(ConfirmGroup.Apps, "Tabs and apps", ConfirmChoice.Follow,
            [
                new("A tab that leads to a new site, connecting an app, and other sites the portal may show in a frame",
                    "PAGE /admin/tabs", "PAGE /admin/tabs/import", "POST /api/admin/v1/tabs", "PATCH /api/admin/v1/tabs/{id:int}", "PUT /api/admin/v1/tabs/by-name/{name}",
                    "POST /api/v2/tabs", "PUT /api/v2/tabs/{id:int}", "PAGE /admin/portal", "PATCH /api/admin/v1/settings/portal"),
                new("App sign-on for Jellyfin and Seerr", "PAGE /admin/sso/apps", "PAGE /admin/sso/jellyfin", "PAGE /admin/sso/seerr"),
                new("Where HomePort reads SHIP's metrics, and with which token", "PAGE /admin/homepage/ship"),
                new("A CA certificate for the homepage apps", "PAGE /admin/homepage", "POST /api/v2/certificate/custom"),
            ]),
        new(ConfirmGroup.Mail, "Email, alerts and logs", ConfirmChoice.Follow,
            [
                new("The email server", "PAGE /admin/email", "PATCH /api/admin/v1/settings/mail"),
                new("Keeping the audit log or the Logbook for a shorter time, turning off a security alert, or sending alerts somewhere else",
                    "PAGE /admin/audit", "PAGE /admin/security-alerts", "PATCH /api/admin/v1/settings/security-alerts", "PAGE /admin/logbook/sources"),
            ]),
        new(ConfirmGroup.Backups, "Backups and imports", ConfirmChoice.Follow,
            [
                new("Importing from Organizr, downloading or restoring a backup, and making an export", "PAGE /admin/import", "PAGE /admin/backups"),
            ]),
        new(ConfirmGroup.Plans, "Changes other apps ask for", ConfirmChoice.EveryTime,
            [
                new("Approving a High-risk plan", "PAGE /admin/plans/{Id}"),
            ]),
    ];

    /// <summary>What everybody confirms on their own account page.</summary>
    public static ConfirmedChange OwnAccount { get; } =
        new("Your own account: setting up two-factor sign-in, new recovery codes, and linking or unlinking a sign-in",
            "PAGE /account/security", "POST /account/security/sign-ins/link", "POST /account/security/sign-ins/unlink");

    public static ConfirmedGroup Find(ConfirmGroup group) => Groups.First(g => g.Group == group);

    public static ConfirmChoice DefaultFor(ConfirmGroup group) => Find(group).Default;

    /// <summary>What "Don't ask" means for a group whose changes can hand out HomePort itself, or null.</summary>
    public static string? Risk(ConfirmGroup group) => group switch
    {
        ConfirmGroup.People => "Anybody using a browser where an Admin is signed in can then make new Admins.",
        ConfirmGroup.SignIn => "Anybody using a browser where an Admin is signed in can then change who gets in.",
        _ => null,
    };

    public static string Words(ConfirmChoice choice) => choice switch
    {
        ConfirmChoice.EveryTime => "Every time",
        ConfirmChoice.Follow => "Follow the setting",
        _ => "Don't ask",
    };
}
