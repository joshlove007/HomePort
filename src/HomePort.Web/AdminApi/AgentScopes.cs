namespace HomePort.Web.AdminApi;

/// <summary>
/// Scopes for HomePort's own admin API (<c>/api/admin/v1</c>, later <c>/mcp</c>). The Organizr-compatible scopes for
/// <c>/api/v2</c> stay in <see cref="ApiTokens.ApiTokenScopes"/>; a token may hold both kinds, an agent token only these.
/// Nothing here lets a token make or change tokens, read a secret's value or the Organizr API key.
/// See docs/admin-api.md#scopes.
/// </summary>
internal static class AgentScopes
{
    /// <summary>Every read: the overview, diagnostics, tabs, categories, groups, settings and the other resources.</summary>
    public const string Read = "read";
    public const string AuditRead = "audit:read";
    /// <summary>
    /// Create and read plans, never apply them. A plan made by a token without <see cref="ConfigApply"/> always needs a
    /// person's approval (<see cref="PlanRules"/>); no scope can approve.
    /// </summary>
    public const string ConfigPlan = "config:plan";
    public const string ConfigApply = "config:apply";
    public const string Users = "users";
    public const string GateRead = "gate:read";
    public const string GateWrite = "gate:write";
    public const string SecretsWrite = "secrets:write";
    public const string Backups = "backups";

    /// <summary>
    /// A Logbook sender's scope (docs/logbook-events.md §5.1): only on a service token of Rigging or SHIP, never with
    /// another scope, and it works only on the Logbook routes.
    /// </summary>
    public const string LogbookWrite = "logbook:write";

    /// <summary>Reading HomePort's certificates (public parts only). <see cref="Read"/> doesn't include it.</summary>
    public const string CertificatesRead = "certificates:read";

    /// <summary>
    /// Getting certificates for HomePort (contract C26): only on Rigging's service token, and only an Admin on the API
    /// tokens page puts it there, confirming it's them. Never the command line, the setup call or a token.
    /// </summary>
    public const string CertificatesWrite = "certificates:write";

    /// <summary>
    /// Changing how people sign in (<c>/settings/sign-in</c>, <c>/directory</c>, <c>/directory-groups</c>,
    /// <c>/single-sign-on</c>, <c>/recovery</c>). Only on a script's token, put there by the Admin it's for on the API tokens
    /// pages, confirming it's them, and it only works while that Admin has a second step
    /// (<see cref="Auth.StepUp.SecondStepAsync"/>). What an Admin confirms on the pages takes <see cref="AdminHigh"/> too.
    /// </summary>
    public const string SigninWrite = "signin:write";

    /// <summary>
    /// Changing HomePort's address and network settings directly (<c>PATCH /address</c>), which takes <see cref="AdminHigh"/>
    /// too. Given and limited like <see cref="SigninWrite"/>. Agents and services make a plan (<c>address.update</c>).
    /// </summary>
    public const string AddressWrite = "address:write";

    /// <summary>
    /// The interim scope for High-risk changes until plans can be approved: only an Admin confirming with a two-factor
    /// code can put it on a token, for at most <see cref="HighMaxLifetime"/>, and never a token or the setup call.
    /// </summary>
    public const string AdminHigh = "admin:high";

    public static readonly TimeSpan HighMaxLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Not a scope: an endpoint any token may call whatever its scopes, because it only ever acts on the token itself
    /// (revoking itself). No token can hold it.
    /// </summary>
    public const string AnyToken = "(any token)";

    /// <summary>Every scope with what it allows, in the order the admin page lists them.</summary>
    public static IReadOnlyList<(string Name, string Description)> All { get; } =
    [
        (Read, "Read the admin API: overview, diagnostics, tabs, categories, groups, settings and other resources, never a secret's value."),
        (AuditRead, "Read the audit log (names, addresses, actions)."),
        (ConfigPlan, "Make and read config plans, never apply them. Without config:apply, every plan it makes waits for your approval, Normal-risk ones too."),
        (ConfigApply, "Make Normal-risk changes: tabs, categories, widgets, portal, announcements, plugins."),
        (Users, "People and groups: create, edit, lock, sessions, links. Making someone an Admin is High risk anyway."),
        (GateRead, "Read the built-in gate and forward auth."),
        (GateWrite, "Change the built-in gate and forward auth. Letting more people in is High risk."),
        (SecretsWrite, "Set secret values (passwords, keys). They can never be read back."),
        (Backups, "Make, list and download database backups and exports."),
        (CertificatesRead, "Read HomePort's certificates: names, dates, issuer and state. Never a private key."),
        (CertificatesWrite, "Get certificates for HomePort and remove its own, for Rigging's service token only. HomePort makes the keys and never gives them out; you confirm it's you."),
        (SigninWrite, "Change how people sign in: the sign-in page, the directory, single sign-on, recovery and sign-up. Nearly all of it needs admin:high too. For a script's token only; you confirm it's you."),
        (AddressWrite, "Change HomePort's address and network settings without a plan, which needs read and admin:high too. A change undoes itself unless an Admin keeps it. For a script's token only; you confirm it's you."),
        (LogbookWrite, "Send signed Logbook events, for Rigging's or SHIP's service token only, and on its own."),
        (AdminHigh, "High-risk changes (sign-in, Admins, the gate's doors) without a plan approval. At most 24 hours; you confirm it's you."),
    ];

    /// <summary>
    /// What an agent token gets when no scopes are named (<c>admin create-token</c>, the setup call) and what the API
    /// tokens page's "For an AI agent" form ticks: read and propose, so every change waits for a person's approval.
    /// Making changes without asking (<see cref="ConfigApply"/>) has to be asked for.
    /// </summary>
    public static IReadOnlyList<string> AgentDefaults { get; } = [Read, ConfigPlan];

    public static IEnumerable<string> Names => All.Select(scope => scope.Name);

    public static bool IsKnown(string scope) => All.Any(s => s.Name == scope);
}

/// <summary>How much harm an admin API call can do. High ones need <see cref="AgentScopes.AdminHigh"/> from a token.</summary>
internal enum AdminRisk
{
    Normal,
    High,
}
