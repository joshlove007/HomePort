using HomePort.Web.AdminApi;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// What each token scope lets a token do, in a few plain words, for the API tokens page: the scope's own name
/// (<c>config:plan</c>) is shown small next to it. The longer descriptions stay with the scopes
/// (<see cref="ApiTokenScopes.All"/>, <see cref="AgentScopes.All"/>).
/// </summary>
internal static class ApiTokenScopeWords
{
    public static string Title(string scope) => scope switch
    {
        AgentScopes.Read => "Read your tabs, apps and groups",
        AgentScopes.AuditRead => "Read the audit log",
        AgentScopes.ConfigPlan => "Propose changes for you to approve",
        AgentScopes.ConfigApply => "Make everyday changes without asking",
        AgentScopes.Users => "Manage people and groups",
        AgentScopes.GateRead => "See who can reach each app",
        AgentScopes.GateWrite => "Change who can reach each app",
        AgentScopes.SecretsWrite => "Set passwords and keys (never read them)",
        AgentScopes.Backups => "Make and download backups",
        AgentScopes.AdminHigh => "Make high-risk changes without asking",
        AgentScopes.CertificatesRead => "See HomePort's certificates",
        AgentScopes.CertificatesWrite => "Get certificates for HomePort",
        AgentScopes.SigninWrite => "Change how people sign in",
        AgentScopes.AddressWrite => "Change HomePort's address and network settings",
        AgentScopes.LogbookWrite => "Send Logbook events",
        ApiTokenScopes.ConfigRead => "Read the settings",
        ApiTokenScopes.ConfigWrite => "Change app passwords and keys",
        ApiTokenScopes.HomepageRead => "Read the homepage's widget data",
        ApiTokenScopes.ForwardAuth => "Pass a reverse proxy's sign-in check",
        ApiTokenScopes.Admin => "Everything the Organizr API key can do",
        ApiTokenScopes.MetricsRead => "Read HomePort's metrics (for Prometheus)",
        _ => scope,
    };
}
