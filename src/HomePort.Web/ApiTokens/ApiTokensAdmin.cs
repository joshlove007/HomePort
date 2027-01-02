using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// The one place API tokens are made, extended, revoked and cleared, whoever asks (the API tokens page, the setup call, the
/// <c>admin create-token</c> command, <c>/api/admin/v1/tokens</c>). Rules that never bend:
/// <list type="bullet">
/// <item>a token never makes a token (there is no API route for it, and this refuses any call that came with one);</item>
/// <item>a token only revokes itself;</item>
/// <item><see cref="AgentScopes.AdminHigh"/> only from an Admin's own page, confirmed (<see cref="FreshCode"/>), for at most 24 hours;</item>
/// <item>a token that never expires is a service token limited to networks, without "apply without approval"
/// (<see cref="NeverExpiresRefusal"/>), and choosing it on the page is confirmed;</item>
/// <item>the token itself is returned once and never stored, logged or audited.</item>
/// </list>
/// </summary>
internal static class ApiTokensAdmin
{
    public const int AgentDefaultDays = 7;
    public const int AgentMaxDays = 30;

    /// <summary>A service integration (Rigging) runs for good, so its tokens live as long as a script's.</summary>
    public const int ServiceDefaultDays = ApiTokenRules.DefaultDays;
    public const int AgentNameLimit = 60;
    public const int NetworkLimit = 10;
    public const string UpdateAction = "apitoken.update";
    public const string WidenedAction = "apitoken.widened";

    /// <summary>Recorded next to a token's own entry when it's made, or changed, to never expire; raises a security alert.</summary>
    public const string NeverExpiresAction = "apitoken.never-expires";

    /// <summary>
    /// The widest public networks a token that never expires may list: one IPv4 block as the internet routes them, and one
    /// site's IPv6. Even <see cref="NetworkLimit"/> of them are only a few places. Private ranges may be any size.
    /// </summary>
    private const int NeverExpiresPublicIPv4Prefix = 24;
    private const int NeverExpiresPublicIPv6Prefix = 48;

    /// <summary>Addresses nobody on the internet has: private, link-local and loopback ones (as <see cref="Network"/> gives them).</summary>
    private static readonly IPNetwork[] PrivateNetworks =
        [.. new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "127.0.0.0/8", "fc00::/7", "fe80::/10", "::1/128" }.Select(Network)];

    /// <summary>IPv6 ranges that can hold all of IPv4 (mapped, compatible, NAT64 and local NAT64): the IPv4 limit counts there.</summary>
    private static readonly IPNetwork[] IPv4InIPv6 =
        [IPNetwork.Parse("::ffff:0:0/96"), IPNetwork.Parse("::/96"), IPNetwork.Parse("64:ff9b::/96"), IPNetwork.Parse("64:ff9b:1::/48")];

    /// <summary>Tunnelled IPv6: an address starts with its Teredo server's, not its user's network, so no part of it is one place.</summary>
    private static readonly IPNetwork Teredo = IPNetwork.Parse("2001::/32");

    /// <summary>What to make.</summary>
    /// <param name="Name">A script token's name; ignored for an agent token, whose name is "&lt;agent&gt; for &lt;admin&gt;".</param>
    internal sealed record TokenRequest(string? Name, int Days, IReadOnlyList<string> Scopes)
    {
        /// <summary><see cref="ApiToken.KindScript"/>, <see cref="ApiToken.KindAgent"/> or <see cref="ApiToken.KindService"/>.</summary>
        public string Kind { get; init; } = ApiToken.KindScript;

        /// <summary>What runs an agent or service token ("Claude Code on my-pc", "Rigging on nas").</summary>
        public string? AgentName { get; init; }

        /// <summary>
        /// <c>rigging</c> or <c>external</c>: the only owner whose tabs and gated apps the token may change (and what
        /// it creates belongs to). Required for a service token, optional for the others.
        /// </summary>
        public string? OwnerScope { get; init; }

        /// <summary>Space- or comma-separated networks (CIDR) it may be used from; empty for anywhere.</summary>
        public string? AllowedNetworks { get; init; }

        /// <summary>It has no end date (<see cref="TokenRequest.Days"/> is ignored); see <see cref="NeverExpiresRefusal"/>.</summary>
        public bool NeverExpires { get; init; }

        /// <summary>The Admin's current two-factor code, for <see cref="AgentScopes.AdminHigh"/> or <see cref="NeverExpires"/> when one is needed.</summary>
        public string? TwoFactorCode { get; init; }

        /// <summary>The <c>admin</c> command's <c>--for</c>: the Admin the token acts for. Others make tokens for themselves.</summary>
        public string? ForUser { get; init; }
    }

    /// <summary>A token as the API lists it: never the token or its hash, only its first characters. <c>Expires</c> is null when it never does.</summary>
    internal sealed record TokenView(
        int Id, string Name, string Kind, string? AgentName, string? OwnerScope, string? Prefix, IReadOnlyList<string> Scopes, string Owner,
        DateTime Created, DateTime? Expires, DateTime? LastUsed, string? LastUsedFrom, DateTime? Revoked, string? AllowedNetworks, string Status)
    {
        /// <summary>Since when it applies its own changes without approval (<see cref="ApiTokenTrust"/>); null when it doesn't.</summary>
        public DateTime? TrustedSince { get; init; }
    }

    /// <summary>
    /// One token as <c>GET /tokens/{id}</c> answers it, with its ETag: <see cref="TokenView"/> without what moves while
    /// it's used or as the clock runs (<see cref="TokenUse"/>), so using a token never makes its ETag stale.
    /// </summary>
    internal sealed record TokenResource(
        int Id, string Name, string Kind, string? AgentName, string? OwnerScope, string? Prefix, IReadOnlyList<string> Scopes, string Owner,
        DateTime Created, DateTime? Expires, DateTime? Revoked, string? AllowedNetworks, DateTime? TrustedSince);

    /// <summary>When and from where a token was last used, and whether it still works (<c>GET /tokens/{id}/use</c>, no ETag).</summary>
    internal sealed record TokenUse(DateTime? LastUsed, string? LastUsedFrom, string Status);

    public static TokenResource ResourceOf(TokenView view) => new(
        view.Id, view.Name, view.Kind, view.AgentName, view.OwnerScope, view.Prefix, view.Scopes, view.Owner, view.Created, view.Expires, view.Revoked, view.AllowedNetworks, view.TrustedSince);

    public static TokenUse UseOf(TokenView view) => new(view.LastUsed, view.LastUsedFrom, view.Status);

    /// <summary>Makes a token. See the class summary for what's refused.</summary>
    public static async Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> CreateAsync(AdminCall call, TokenRequest request, CancellationToken cancellationToken)
    {
        if (call.IsToken)
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden, "A token can't make tokens. An Admin makes them on the API tokens page or with admin create-token.", Code: "token.by-token"));
        }

        var db = call.Db;
        User? owner;
        if (call.Via.Kind == AdminVia.Cli)
        {
            owner = await db.Users.FirstOrDefaultAsync(u => u.Username == request.ForUser, cancellationToken);
            if (owner is not { GroupId: GroupLevels.Admin, Locked: false, Disabled: false })
            {
                return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "A token acts for an Admin who can sign in: name one with --for.", Code: "token.owner"));
            }
        }
        else if (call.Caller is { Id: { } callerId, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            owner = await db.Users.FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken);
        }
        else
        {
            owner = null;
        }

        if (owner is null)
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden, ApiTokenRules.AdminOnly));
        }

        var (row, error) = Check(owner, request, call.Now);
        if (error is not null)
        {
            return (null, error);
        }

        // The code is checked (and used up) only once everything else is fine, so a typo elsewhere doesn't burn it.
        // One code covers all of them.
        var secondStep = request.Scopes.FirstOrDefault(TakesSecondStep);
        if (secondStep is not null && await CheckOnPageAsync(call, owner, secondStep, request.TwoFactorCode, cancellationToken) is { } refused)
        {
            return (null, refused);
        }

        if (request.Scopes.FirstOrDefault(IsForScripts) is { } forScripts && await NeedsOwnSecondStepAsync(call, owner, forScripts, cancellationToken) is { } without)
        {
            return (null, without);
        }

        // The command line has no one to ask: whoever runs it has the server. It's still audited and alerted. A code works
        // once, so one confirmation covers both.
        if (request.NeverExpires && secondStep is null && call.Via.Kind != AdminVia.Cli && await CheckNeverExpiresCodeAsync(call, owner, request.TwoFactorCode, cancellationToken) is { } unconfirmed)
        {
            return (null, unconfirmed);
        }

        // Every other token a person makes: it outlives their session, and a password change. The setup call has its own token.
        if (secondStep is null && !request.NeverExpires && call.Via.Kind is not (AdminVia.Cli or AdminVia.Setup) &&
            await SignInProof.RequireAsync(call, ConfirmGroup.Tokens, request.TwoFactorCode, "token-create-code", cancellationToken) is { } notConfirmed)
        {
            return (null, notConfirmed);
        }

        return (await WriteAsync(call, owner, row!, cancellationToken), null);
    }

    /// <summary>
    /// Why a token like this can't be one that never expires, or null when it can. A stolen one would work for good, so it
    /// has to be of use only from a few networks and unable to change anything big without a person. Checked wherever any
    /// of these change, and again each time the token is used.
    /// </summary>
    public static string? NeverExpiresRefusal(string kind, IReadOnlyCollection<string> scopes, string? networks, bool trusted)
    {
        if (kind != ApiToken.KindService || scopes.Contains(AgentScopes.AdminHigh))
        {
            return "Only a service token can never expire.";
        }

        // The Logbook contract ends a sender's token within a year (docs/logbook-events.md).
        if (scopes.Contains(AgentScopes.LogbookWrite))
        {
            return "A token that sends Logbook events always has an end date.";
        }

        if (!LimitsNetworks(networks))
        {
            return "A token that never expires must be limited to the networks it's used from (like 192.168.1.10/32). " + NeverExpiresNetworksHint +
                " Teredo addresses (2001::/32) can't be used.";
        }

        return trusted ? "A token that applies without approval always has an end date. Turn that off first." : null;
    }

    /// <summary>How wide those networks may be, for the refusal and the pages.</summary>
    public const string NeverExpiresNetworksHint = "Private networks can be any size; public ones at most /24 (IPv4) or /48 (IPv6).";

    /// <summary>Whether the networks are a real limit: some are listed, and each is private or a narrow public one.</summary>
    private static bool LimitsNetworks(string? networks)
    {
        var listed = (NormalizeNetworks(networks) ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Network).ToList();
        return listed.Count > 0 && listed.All(network => PrivateNetworks.Any(range => Within(network, range)) ||
            !Within(network, Teredo) && network.PrefixLength >= (IPv4InIPv6.Any(range => Within(network, range) || Within(range, network))
                ? 96 + NeverExpiresPublicIPv4Prefix
                : NeverExpiresPublicIPv6Prefix));

        static bool Within(IPNetwork inner, IPNetwork outer) => inner.PrefixLength >= outer.PrefixLength && outer.Contains(inner.BaseAddress);
    }

    /// <summary>
    /// Takes away a token's end date, once its owner confirmed it's them on the API tokens page.
    /// <see cref="ExtendAsync"/> gives it one again.
    /// </summary>
    public static async Task<AdminError?> SetNeverExpiresAsync(AdminCall call, int id, string? twoFactorCode, CancellationToken cancellationToken)
    {
        var (row, error) = await FindToExtendAsync(call, id, cancellationToken);
        if (row is null)
        {
            return error;
        }

        if (row.NeverExpires)
        {
            return null;
        }

        if (NeverExpiresRefusal(row.Kind, ApiTokenScopes.Parse(row.Scopes), row.AllowedNetworks, row.TrustedSince is not null) is { } refusal)
        {
            return NeverExpiresInvalid(refusal);
        }

        if (await CheckNeverExpiresCodeAsync(call, row.User!, twoFactorCode, cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        row.Expires = ApiToken.Never;
        AdminAudit.Add(call, "apitoken.extend", AdminAudit.Describe("API token", row.Id, row.Name) + "; now never expires");
        AddNeverExpiresAudit(call, row.Id);
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static AdminError NeverExpiresInvalid(string message) =>
        new(StatusCodes.Status422UnprocessableEntity, message, Code: "token.never-expires");

    // An action of its own, so the alert needs nothing from the token's own (chosen) name.
    private static void AddNeverExpiresAudit(AdminCall call, int id) =>
        AdminAudit.Add(call, NeverExpiresAction, string.Create(CultureInfo.InvariantCulture, $"API token {id}"));

    private static async Task<AdminError?> CheckNeverExpiresCodeAsync(AdminCall call, User owner, string? code, CancellationToken cancellationToken) =>
        (await SignInProof.RequireAsync(call, ConfirmGroup.StrongTokens, code, "token-never-expires-code", cancellationToken, ConfirmNeed.SecondStep)).Named("token.never-expires-");

    /// <summary>
    /// Pushes a token's end date out to <paramref name="days"/> from now, up to its kind's maximum, so whatever uses it
    /// keeps working without a new token. Only its owner, on the API tokens page, confirming it's them; an <c>admin:high</c>
    /// one again for 24 hours. One that never expires gets an end date again, any within the maximum, without asking. An
    /// ended or revoked token stays ended.
    /// </summary>
    public static async Task<AdminError?> ExtendAsync(AdminCall call, int id, int days, string? twoFactorCode, CancellationToken cancellationToken)
    {
        var (row, error) = await FindToExtendAsync(call, id, cancellationToken);
        if (row is null)
        {
            return error;
        }

        var now = call.Now;
        var high = ApiTokenScopes.Parse(row.Scopes).Contains(AgentScopes.AdminHigh);
        var maxDays = high ? 1 : MaxDaysFor(row.Kind);
        if (days < 1 || days > maxDays)
        {
            return Invalid("days", high ? "A token with admin:high works for 1 day (24 hours) at most." : $"Extend it to end within 1 to {maxDays} days.");
        }

        var expires = high ? now + AgentScopes.HighMaxLifetime : now.AddDays(days);
        if (!row.NeverExpires && expires <= row.Expires)
        {
            return Invalid("days", "It already ends later than that.");
        }

        if (high && await CheckOnPageAsync(call, row.User!, AgentScopes.AdminHigh, twoFactorCode, cancellationToken) is { } refused)
        {
            return refused;
        }

        // Giving one that never expires an end date only takes something away.
        if (!high && !row.NeverExpires && await SignInProof.RequireAsync(call, ConfirmGroup.Tokens, twoFactorCode, "token-extend-code", cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        row.Expires = expires;
        var detail = string.Create(CultureInfo.InvariantCulture, $"{AdminAudit.Describe("API token", row.Id, row.Name)}; now expires {expires:yyyy-MM-dd HH:mm} UTC");
        AdminAudit.Add(call, high ? HighExtendAction : "apitoken.extend", high ? "HIGH RISK, admin:high for 24 more hours: " + detail : detail);
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>The active token whose end date its own Admin is changing on the API tokens page, or why they can't.</summary>
    private static async Task<(ApiToken? Row, AdminError? Error)> FindToExtendAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { Id: { } callerId, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden, "Only an Admin extends a token, on the API tokens page.", Code: "token.extend-forbidden"));
        }

        var row = await call.Db.ApiTokens.Include(t => t.User).FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (row is null || row.Revoked is not null || row.Expires <= call.Now)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "That token has ended. Make a new one.", Code: "token.ended"));
        }

        return row.UserId == callerId ? (row, null)
            : (null, new AdminError(StatusCodes.Status403Forbidden, $"Only {row.User!.Username}, who it acts for, can extend it.", Code: "token.extend-owner"));
    }

    /// <summary>Edits an active token on its own Admin's page. Adding any permission or network access needs a fresh code.</summary>
    public static async Task<AdminError?> UpdateAsync(AdminCall call, int id, IReadOnlyList<string> scopes, string? allowedNetworks,
        string? twoFactorCode, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Via.Kind != AdminVia.Ui || call.Caller is not { Id: { } callerId, GroupId: GroupLevels.Admin, IsScopedToken: false })
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Only an Admin edits a token, on the API tokens page.", Code: "token.update-forbidden");
        }

        var row = await call.Db.ApiTokens.Include(t => t.User).FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (row is null)
        {
            return new AdminError(StatusCodes.Status404NotFound, "There's no token with that id.", Code: "token.not-found");
        }
        if (row.UserId != callerId)
        {
            return new AdminError(StatusCodes.Status403Forbidden, $"Only {row.User!.Username}, who it acts for, can edit it.", Code: "token.update-owner");
        }
        if (row.Revoked is not null || row.Expires <= call.Now)
        {
            return new AdminError(StatusCodes.Status409Conflict, "That token has ended. Make a new one.", Code: "token.ended");
        }

        var oldScopes = ApiTokenScopes.Parse(row.Scopes);
        if (scopes.Contains(AgentScopes.AdminHigh) && !oldScopes.Contains(AgentScopes.AdminHigh))
        {
            return Invalid("scopes", "admin:high can't be added to an existing token. Make a new token for it.");
        }

        var (_, error) = Check(row.User!, new TokenRequest(row.Name, 1, scopes)
        {
            Kind = row.Kind, AgentName = row.AgentName, OwnerScope = row.OwnerScope, AllowedNetworks = allowedNetworks,
            NeverExpires = row.NeverExpires,
        }, call.Now);
        if (error is not null)
        {
            return error;
        }

        var newScopes = ApiTokenScopes.Format(scopes.Distinct(StringComparer.Ordinal));
        var networks = NormalizeNetworks(allowedNetworks)!;
        var oldNetworks = row.AllowedNetworks ?? string.Empty;
        var scopeWidened = scopes.Any(scope => !oldScopes.Contains(scope));
        var networksWidened = NetworksWidened(oldNetworks, networks);
        if (scopeWidened || networksWidened)
        {
            // certificates:write, signin:write and address:write take a second step, as when making the token.
            var unconfirmed = NeedsSecondStep(scopes.Except(oldScopes, StringComparer.Ordinal))
                ? await SignInProof.RequireAsync(call, ConfirmGroup.StrongTokens, twoFactorCode, UpdatePurpose, cancellationToken, ConfirmNeed.SecondStep)
                : await SignInProof.RequireAsync(call, ConfirmGroup.Tokens, twoFactorCode, UpdatePurpose, cancellationToken);
            if (unconfirmed is not null)
            {
                return unconfirmed.Named("token.update-");
            }

            if (scopes.Except(oldScopes, StringComparer.Ordinal).FirstOrDefault(IsForScripts) is { } forScripts &&
                await NeedsOwnSecondStepAsync(call, row.User!, forScripts, cancellationToken) is { } without)
            {
                return without;
            }
        }

        var changes = new List<string>();
        if (row.Scopes != newScopes)
        {
            changes.Add($"scopes {row.Scopes} to {newScopes}");
            row.Scopes = newScopes;
        }
        if (oldNetworks != networks)
        {
            changes.Add($"allowed networks {(oldNetworks.Length == 0 ? "anywhere" : oldNetworks)} to {(networks.Length == 0 ? "anywhere" : networks)}");
            row.AllowedNetworks = networks.Length == 0 ? null : networks;
        }
        if (row.TrustedSince is not null && !ApiTokenTrust.Eligible(row.Kind, row.OwnerScope, ApiTokenScopes.Parse(row.Scopes)))
        {
            row.TrustedSince = null;
            changes.Add("apply without approval off");
        }
        if (changes.Count == 0)
        {
            return null;
        }

        AdminAudit.Add(call, UpdateAction, AdminAudit.Describe("API token", row.Id, row.Name, changes));
        if (scopeWidened || networksWidened)
        {
            // A separate fixed action lets the alerts know it widened, without reading token-chosen detail.
            AdminAudit.Add(call, WidenedAction, string.Create(CultureInfo.InvariantCulture, $"API token {row.Id}"));
        }
        await call.Db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private const string UpdatePurpose = "token-update-code";

    /// <summary>Whether a token only gets one of these with a second step, not with a password alone.</summary>
    public static bool NeedsSecondStep(IEnumerable<string> scopes) => scopes.Any(TakesSecondStep);

    private static bool TakesSecondStep(string scope) => scope is AgentScopes.AdminHigh or AgentScopes.CertificatesWrite || IsForScripts(scope);

    /// <summary>Only on a script's token, whose Admin gives it on the API tokens page and has a second step.</summary>
    internal static bool IsForScripts(string scope) => scope is AgentScopes.SigninWrite or AgentScopes.AddressWrite;

    // Also while sensitive actions aren't confirmed: without one the token wouldn't work anyway.
    private static async Task<AdminError?> NeedsOwnSecondStepAsync(AdminCall call, User owner, string scope, CancellationToken cancellationToken) =>
        await StepUp.SecondStepAsync(call.Services, owner.Id, cancellationToken) switch
        {
            SecondStep.Has => null,
            SecondStep.NotNow => new AdminError(StatusCodes.Status503ServiceUnavailable,
                "HomePort can't check your second step right now: your single sign-on can't be reached. Try again later, or set up two-factor sign-in under Account > Security.", Code: "token.signin-not-now"),
            _ => new AdminError(StatusCodes.Status409Conflict,
                $"{scope} only works while you have a second step. Set up two-factor sign-in under Account > Security first.", Code: "token.signin-needs-2fa"),
        };

    /// <summary>Whether a newly allowed network includes anything outside the old restriction.</summary>
    public static bool NetworksWidened(string? oldNetworks, string? newNetworks)
    {
        if (NormalizeNetworks(oldNetworks) is not { } before || NormalizeNetworks(newNetworks) is not { } after)
        {
            return false;
        }
        var old = before.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var next = after.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (old.Length == 0 || next.Length == 0)
        {
            return old.Length != 0 && next.Length == 0;
        }
        return next.Any(network => !CoversNetwork(old.Select(Network).ToArray(), Network(network)));
    }

    private static IPNetwork Network(string network)
    {
        var value = IPNetwork.Parse(network);
        return value.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? new IPNetwork(value.BaseAddress.MapToIPv6(), value.PrefixLength + 96) : value;
    }

    private static bool CoversNetwork(IReadOnlyList<IPNetwork> old, IPNetwork next)
    {
        if (old.Any(outer => outer.BaseAddress.AddressFamily == next.BaseAddress.AddressFamily &&
            outer.PrefixLength <= next.PrefixLength && outer.Contains(next.BaseAddress)))
        {
            return true;
        }

        var inside = old.Where(outer => outer.BaseAddress.AddressFamily == next.BaseAddress.AddressFamily &&
            outer.PrefixLength > next.PrefixLength && next.Contains(outer.BaseAddress)).ToArray();
        if (inside.Length == 0)
        {
            return false;
        }

        var bytes = next.BaseAddress.GetAddressBytes();
        var prefix = next.PrefixLength;
        var first = new IPNetwork(new IPAddress(bytes), prefix + 1);
        bytes[prefix / 8] |= (byte)(1 << (7 - prefix % 8));
        var second = new IPNetwork(new IPAddress(bytes), prefix + 1);
        return CoversNetwork(inside, first) && CoversNetwork(inside, second);
    }

    /// <summary>The longest a token of <paramref name="kind"/> may run from when it's made or extended.</summary>
    public static int MaxDaysFor(string kind) => kind == ApiToken.KindAgent ? AgentMaxDays : ApiTokenRules.MaxDays;

    /// <summary>The token row <paramref name="request"/> describes (without its hash yet), or why it can't be made.</summary>
    private static (ApiToken? Row, AdminError? Error) Check(User owner, TokenRequest request, DateTime now)
    {
        var service = request.Kind == ApiToken.KindService;
        var agent = request.Kind == ApiToken.KindAgent || service;
        if (!agent && request.Kind != ApiToken.KindScript)
        {
            return (null, Invalid("kind", "A token is for a script, an AI agent or a service."));
        }

        string? ownerScope = null;
        if (!string.IsNullOrWhiteSpace(request.OwnerScope) || service)
        {
            if (ItemOwners.Parse(request.OwnerScope) is not { } limit || limit == ItemOwner.HomePort)
            {
                return (null, Invalid("ownerScope", "Say whose items it may change: rigging, ship or external. A service token always says."));
            }

            ownerScope = ItemOwners.Name(limit);
        }

        string name;
        string? agentName = null;
        if (agent)
        {
            agentName = request.AgentName?.Trim();
            if (string.IsNullOrEmpty(agentName) || agentName.Length > AgentNameLimit || agentName.Any(char.IsControl))
            {
                return (null, Invalid("agentName", $"Say what runs it, on one line of at most {AgentNameLimit} characters (\"Claude Code on my-pc\")."));
            }

            name = $"{agentName} for {owner.Username}";
            name = name.Length > 130 ? name[..130] : name;
        }
        else
        {
            name = request.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                return (null, Invalid("name", "Give the token a name, so you know later what uses it."));
            }

            if (name.Length > ApiTokenRules.NameLimit || name.Any(char.IsControl))
            {
                return (null, Invalid("name", $"Use a name of at most {ApiTokenRules.NameLimit} characters, on one line."));
            }
        }

        var maxDays = MaxDaysFor(request.Kind);
        if (!request.NeverExpires && (request.Days < 1 || request.Days > maxDays))
        {
            return (null, Invalid("days", $"A{(service ? " service" : agent ? "n agent" : string.Empty)} token must end within 1 to {maxDays} days."));
        }

        var scopes = request.Scopes.Distinct(StringComparer.Ordinal).ToList();
        if (scopes.Count == 0 || !scopes.All(ApiTokenScopes.IsKnown))
        {
            return (null, Invalid("scopes", "Choose at least one scope, from the list."));
        }

        if (agent && !scopes.All(AgentScopes.IsKnown))
        {
            return (null, Invalid("scopes", "An agent or service token only gets admin API scopes (read, config:plan, ...), never the Organizr API's."));
        }

        var high = scopes.Contains(AgentScopes.AdminHigh);
        if (scopes.Contains(AgentScopes.LogbookWrite))
        {
            if (!service || scopes.Count != 1)
            {
                return (null, Invalid("scopes", "logbook:write is for a service token and goes alone; a sender that also reads HomePort gets a second token."));
            }

            if (!Logbook.LogbookSources.IsSenderKind(ItemOwners.Parse(ownerScope)))
            {
                return (null, Invalid("ownerScope", "Only Rigging and SHIP send Logbook events so far."));
            }
        }

        if (scopes.Contains(AgentScopes.CertificatesWrite) && !(service && ItemOwners.Parse(ownerScope) == ItemOwner.Rigging))
        {
            return (null, Invalid("scopes", "certificates:write is only for Rigging's service token."));
        }

        if (agent && scopes.Find(IsForScripts) is { } forScripts)
        {
            return (null, Invalid("scopes", $"{forScripts} is only for a script's token, never an agent's or a service's."));
        }

        if (scopes.Contains(AgentScopes.AddressWrite) && !(high && scopes.Contains(AgentScopes.Read)))
        {
            return (null, Invalid("scopes", "address:write does nothing without read and admin:high."));
        }

        if (high && service)
        {
            return (null, Invalid("scopes", "A service token never gets admin:high: its High-risk changes wait for a person's approval."));
        }
        if (high && request.Days != 1)
        {
            return (null, Invalid("days", "A token with admin:high works for 1 day (24 hours) at most."));
        }

        if (NormalizeNetworks(request.AllowedNetworks) is not { } networks)
        {
            return (null, Invalid("allowedNetworks", $"List at most {NetworkLimit} networks like 192.168.1.0/24 or 10.0.0.5/32."));
        }

        if (request.NeverExpires && NeverExpiresRefusal(request.Kind, scopes, networks, trusted: false) is { } refusal)
        {
            return (null, NeverExpiresInvalid(refusal));
        }

        return (new ApiToken
        {
            Name = name,
            Kind = request.Kind,
            AgentName = agentName,
            OwnerScope = ownerScope,
            TokenHash = string.Empty,
            Scopes = ApiTokenScopes.Format(scopes),
            AllowedNetworks = networks.Length == 0 ? null : networks,
            UserId = owner.Id,
            Created = now,
            Expires = request.NeverExpires ? ApiToken.Never : high ? now + AgentScopes.HighMaxLifetime : now.AddDays(request.Days),
        }, null);
    }

    private static async Task<ApiTokenRules.NewApiToken> WriteAsync(AdminCall call, User owner, ApiToken row, CancellationToken cancellationToken)
    {
        var token = ApiTokenRules.Generate();
        row.TokenHash = ApiToken.HashOf(token);
        row.Prefix = token[..ApiToken.PrefixLength];
        call.Db.ApiTokens.Add(row);
        await call.Db.SaveChangesAsync(cancellationToken);
        var high = ApiTokenScopes.Parse(row.Scopes).Contains(AgentScopes.AdminHigh);

        var detail = string.Create(CultureInfo.InvariantCulture,
            $"{AdminAudit.Describe("API token", row.Id, row.Name)}; {row.Kind} for {owner.Username}; scopes {row.Scopes}; ") +
            (row.NeverExpires ? "never expires" : string.Create(CultureInfo.InvariantCulture, $"expires {row.Expires:yyyy-MM-dd HH:mm} UTC"));
        if (row.AllowedNetworks is not null)
        {
            detail += "; only from " + row.AllowedNetworks;
        }

        if (row.OwnerScope is not null)
        {
            detail += "; only " + row.OwnerScope + "'s items";
        }

        // admin:high gets an action of its own, so the audit page and the security alerts make it stand out.
        AdminAudit.Add(call, high ? HighAction : "apitoken.create", high ? "HIGH RISK, admin:high for 24 hours: " + detail : detail);
        if (row.NeverExpires)
        {
            AddNeverExpiresAudit(call, row.Id);
        }

        await call.Db.SaveChangesAsync(cancellationToken);
        return new ApiTokenRules.NewApiToken(row.Id, row.Name, token, row.Expires);
    }

    /// <summary>The audit action for a token made with <see cref="AgentScopes.AdminHigh"/>.</summary>
    public const string HighAction = "apitoken.create-high";

    /// <summary>The audit action for an <see cref="AgentScopes.AdminHigh"/> token given another 24 hours.</summary>
    public const string HighExtendAction = "apitoken.extend-high";

    /// <summary>
    /// <see cref="AgentScopes.AdminHigh"/>, <see cref="AgentScopes.CertificatesWrite"/>, <see cref="AgentScopes.SigninWrite"/> and <see cref="AgentScopes.AddressWrite"/> only from an Admin on the API tokens page, who confirms it's them
    /// (<see cref="ConfirmNeed.SecondStep"/>).
    /// </summary>
    private static async Task<AdminError?> CheckOnPageAsync(AdminCall call, User owner, string scope, string? code, CancellationToken cancellationToken)
    {
        if (call.Via.Kind != AdminVia.Ui || call.Caller.Id != owner.Id ||
            call.Services.GetService<RequestLimits>() is null || call.Services.GetService<SecretStore>() is null)
        {
            return new AdminError(StatusCodes.Status403Forbidden,
                scope + " is only given on the API tokens page, by the Admin the token is for, confirming it's them.", Code: "token.high-needs-page");
        }

        return (await SignInProof.RequireAsync(call, ConfirmGroup.StrongTokens, code, "admin-high-code", cancellationToken, ConfirmNeed.SecondStep)).Named("token.high-");
    }

    /// <summary>The tokens, newest first, from <paramref name="afterId"/> (a page's cursor) on.</summary>
    public static async Task<(List<TokenView> Items, int? Next)> ListAsync(HomePortDb db, DateTime now, int limit, int? afterId, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 500);
        var query = db.ApiTokens.AsNoTracking();
        if (afterId is { } after)
        {
            query = query.Where(t => t.Id < after);
        }

        var rows = await query.OrderByDescending(t => t.Id).Take(limit + 1)
            .Select(t => new { Token = t, Owner = t.User!.Username })
            .ToListAsync(cancellationToken);
        var items = rows.Take(limit).Select(r => View(r.Token, r.Owner, now)).ToList();
        return (items, rows.Count > limit ? items[^1].Id : null);
    }

    public static async Task<TokenView?> FindAsync(HomePortDb db, int id, DateTime now, CancellationToken cancellationToken) =>
        await db.ApiTokens.AsNoTracking().Where(t => t.Id == id).Select(t => new { Token = t, Owner = t.User!.Username }).FirstOrDefaultAsync(cancellationToken)
            is { } row ? View(row.Token, row.Owner, now) : null;

    /// <summary>A token's ETag: the hash of its <see cref="TokenResource"/>, which leaves out its use and status.</summary>
    public static string ETagOf(TokenView view) => ETags.For(ResourceOf(view));

    private static TokenView View(ApiToken t, string owner, DateTime now) => new(
        t.Id, t.Name, t.Kind, t.AgentName, t.OwnerScope, t.Prefix is null ? null : t.Prefix + "…", ApiTokenScopes.Parse(t.Scopes), owner,
        t.Created, t.NeverExpires ? null : t.Expires, t.LastUsed, t.LastUsedFrom, t.Revoked, t.AllowedNetworks,
        t.Revoked is not null ? "revoked" : t.Expires <= now ? "expired" : "active")
    {
        TrustedSince = t.TrustedSince,
    };

    /// <summary>
    /// Revokes token <paramref name="id"/> at once. A token may only revoke itself; anything else needs a person (an
    /// Admin) or the server. <paramref name="ifMatch"/> is the token's ETag when the caller sent one.
    /// </summary>
    public static async Task<AdminError?> RevokeAsync(AdminCall call, int id, string? ifMatch, CancellationToken cancellationToken)
    {
        if (call.IsToken ? call.Via.TokenId != id : call.Caller is not { GroupId: GroupLevels.Admin, IsScopedToken: false } && call.Via.Kind != AdminVia.Cli)
        {
            return new AdminError(StatusCodes.Status403Forbidden,
                call.IsToken ? "A token can only revoke itself. Revoke others on the API tokens page." : ApiTokenRules.AdminOnly, Code: "token.revoke-forbidden");
        }

        var now = call.Now;
        if (await FindAsync(call.Db, id, now, cancellationToken) is not { } view)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That token is gone already", Code: "token.not-found");
        }

        if (ETags.Mismatch(ETagOf(view), ifMatch) is { } stale)
        {
            return stale;
        }

        var row = await call.Db.ApiTokens.FirstAsync(t => t.Id == id, cancellationToken);
        if (row.Revoked is null)
        {
            row.Revoked = now;
            AdminAudit.Add(call, "apitoken.revoke", AdminAudit.Describe("API token", row.Id, row.Name) + (call.IsToken ? ", by itself" : string.Empty));
            if (call.IsToken)
            {
                await Logbook.LogbookSources.NoteDisconnectedAsync(call, row.Id, now, cancellationToken);
            }

            await call.Db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }

    /// <summary>Deletes every revoked or expired token. People and the server only.</summary>
    public static async Task<(int Cleared, AdminError? Error)> ClearEndedAsync(AdminCall call, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Caller is not { GroupId: GroupLevels.Admin, Id: not null })
        {
            return (0, new AdminError(StatusCodes.Status403Forbidden, call.IsToken ? "Only a person clears ended tokens." : ApiTokenRules.AdminOnly, Code: "token.clear-forbidden"));
        }

        var now = call.Now;
        var cleared = await call.Db.ApiTokens.Where(t => t.Revoked != null || t.Expires <= now).ExecuteDeleteAsync(cancellationToken);
        if (cleared > 0)
        {
            AdminAudit.Add(call, "apitoken.clear", string.Create(CultureInfo.InvariantCulture, $"{cleared} revoked or expired API token(s)"));
            await call.Db.SaveChangesAsync(cancellationToken);
        }

        return (cleared, null);
    }

    /// <summary>The stored form of a network list (space separated, each normalized), "" for none, null when invalid.</summary>
    internal static string? NormalizeNetworks(string? text)
    {
        var parts = (text ?? string.Empty).Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > NetworkLimit)
        {
            return null;
        }

        var networks = new List<string>();
        foreach (var part in parts)
        {
            if (IPNetwork.TryParse(part, out var network))
            {
                networks.Add(network.ToString());
            }
            else if (IPAddress.TryParse(part, out var single))
            {
                networks.Add(new IPNetwork(single, single.GetAddressBytes().Length * 8).ToString());
            }
            else
            {
                return null;
            }
        }

        return string.Join(' ', networks.Distinct(StringComparer.Ordinal));
    }

    private static AdminError Invalid(string field, string message) =>
        new(StatusCodes.Status422UnprocessableEntity, message, Code: "token.invalid-" + field.ToLowerInvariant());
}
