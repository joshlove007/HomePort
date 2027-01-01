using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace HomePort.Web.AdminApi;

/// <summary>
/// Who may call <c>/api/admin/v1</c> (and <c>/openapi/v1.json</c>): an API token in <c>Authorization: Bearer hp_...</c>,
/// acting only within its scopes, or else an Admin or Co-Admin session (cookie; writes also need the antiforgery
/// header). A bearer header always wins: a request carrying one is judged by the token alone, never by a cookie that
/// came with it. The install-wide Organizr API key, the <c>Token</c> header and <c>?apikey=</c> never work here.
/// Every endpoint says what it needs with <see cref="AdminApiAccessExtensions.RequireAdminApi{TBuilder}"/>.
/// </summary>
internal static class AgentAuth
{
    public const string Scheme = "HomePort.AdminApi";

    private const string TokenIdClaim = "homeport:api-token";
    private const string TokenNameClaim = "homeport:api-token-name";
    private const string TokenKindClaim = "homeport:api-token-kind";
    private const string OwnerIdClaim = "homeport:api-token-owner";
    private const string OwnerNameClaim = "homeport:api-token-owner-name";
    private const string ScopeClaim = "homeport:scope";
    private const string OwnerScopeClaim = "homeport:owner-scope";
    private const string TrustedClaim = "homeport:api-token-trusted";

    /// <summary>Set on the request when its bearer token was presented and refused, so the 401 says so.</summary>
    private const string RefusedItem = "homeport:admin-api-refused";

    /// <summary>Set on the request by the authorization check: why a signed-in caller or token was refused.</summary>
    internal const string ForbiddenItem = "homeport:admin-api-forbidden";

    /// <summary>
    /// The caller of an admin API request, once authenticated: a token (<see cref="TokenId"/> set, acting for its owner
    /// with <see cref="Scopes"/>) or a person's session.
    /// </summary>
    internal sealed record ApiCaller(int UserId, string Username, int GroupId, string? SessionId, int? TokenId, string? TokenName, string? TokenKind, IReadOnlySet<string>? Scopes)
    {
        /// <summary>A token's owner limit (<see cref="ApiToken.OwnerScope"/>); null for none.</summary>
        public ItemOwner? OwnerScope { get; init; }

        /// <summary>A token that changes its own items without approval (<see cref="ApiTokenTrust"/>).</summary>
        public bool Trusted { get; init; }

        public bool IsToken => TokenId is not null;

        /// <summary>A token may do what its scopes say; a session what its level allows (an Admin everything).</summary>
        public bool Has(string scope) => Scopes is null ? GroupLevels.Allows(GroupId, GroupLevels.CoAdmin) : Scopes.Contains(scope);

        /// <summary>For logs and audit details: <c>API token 12</c> or <c>user 3</c>.</summary>
        public string Describe() => TokenId is { } id
            ? "API token " + id.ToString(CultureInfo.InvariantCulture)
            : "user " + UserId.ToString(CultureInfo.InvariantCulture);

        /// <summary>The rate limits' and idempotency keys' partition: <c>token:12</c> or <c>user:3</c>.</summary>
        public string Key => TokenId is { } id
            ? "token:" + id.ToString(CultureInfo.InvariantCulture)
            : "user:" + UserId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The authenticated admin API caller, or null (not authenticated by this scheme, or a guest).</summary>
    public static ApiCaller? CallerFrom(ClaimsPrincipal user)
    {
        if (user.Identities.FirstOrDefault(identity => identity.AuthenticationType == Scheme) is { } token)
        {
            // An owner limit that doesn't read as one never turns into no limit: the caller is nobody instead.
            var ownerScope = token.FindFirst(OwnerScopeClaim)?.Value;
            return int.TryParse(token.FindFirst(TokenIdClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                   int.TryParse(token.FindFirst(OwnerIdClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) &&
                   (ownerScope is null || ItemOwners.Parse(ownerScope) is not null)
                ? new ApiCaller(owner, token.FindFirst(OwnerNameClaim)?.Value ?? string.Empty, GroupLevels.Admin, null, id,
                    token.FindFirst(TokenNameClaim)?.Value, token.FindFirst(TokenKindClaim)?.Value,
                    token.FindAll(ScopeClaim).Select(c => c.Value).ToHashSet(StringComparer.Ordinal))
                {
                    OwnerScope = ItemOwners.Parse(ownerScope),
                    Trusted = token.HasClaim(TrustedClaim, "true"),
                }
                : null;
        }

        var person = CurrentUser.From(user);
        return person is { Id: { } userId, Username: { } name } && person.Meets(GroupLevels.CoAdmin)
            ? new ApiCaller(userId, name, person.GroupId, person.SessionId, null, null, null, null)
            : null;
    }

    /// <summary>The <see cref="AdminCall"/> for an admin API request (see <see cref="AdminCall.BindAsync"/>).</summary>
    public static AdminCall? CallFor(HttpContext http)
    {
        if (CallerFrom(http.User) is not { } caller)
        {
            return null;
        }

        return caller.IsToken
            ? new AdminCall(http.RequestServices, new CurrentUser(caller.UserId, caller.Username, GroupLevels.Admin, null) { IsScopedToken = true },
                AdminVia.Token(caller.TokenId!.Value, caller.TokenName ?? string.Empty), caller.Scopes)
            {
                OwnerScope = caller.OwnerScope,
                Trust = caller.Trusted && http.GetEndpoint()?.Metadata.GetMetadata<AdminApiAccess>() is { OwnItems: true } ? new TrustedUse() : null,
            }
            : new AdminCall(http.RequestServices, new CurrentUser(caller.UserId, caller.Username, caller.GroupId, caller.SessionId), new AdminVia(AdminVia.Api));
    }

    /// <summary>
    /// The token in <c>Authorization: Bearer ...</c>, whatever it looks like: empty when the scheme came without one, null
    /// only when the request didn't choose Bearer at all.
    /// </summary>
    internal static string? Bearer(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString().Trim();
        return authorization.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) &&
               (authorization.Length == 6 || char.IsWhiteSpace(authorization[6]))
            ? authorization[6..].Trim()
            : null;
    }

    internal static ClaimsPrincipal PrincipalFor(ApiTokenAuth.Caller token)
    {
        var identity = new ClaimsIdentity(Scheme);
        identity.AddClaim(new Claim(TokenIdClaim, token.Id.ToString(CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(TokenNameClaim, token.Name));
        identity.AddClaim(new Claim(TokenKindClaim, token.Kind));
        identity.AddClaim(new Claim(OwnerIdClaim, token.OwnerId.ToString(CultureInfo.InvariantCulture)));
        identity.AddClaim(new Claim(OwnerNameClaim, token.OwnerName));
        if (token.OwnerScope is { } owner)
        {
            identity.AddClaim(new Claim(OwnerScopeClaim, owner));
        }

        if (token.Trusted)
        {
            identity.AddClaim(new Claim(TrustedClaim, "true"));
        }

        foreach (var scope in token.Scopes)
        {
            identity.AddClaim(new Claim(ScopeClaim, scope));
        }

        return new ClaimsPrincipal(identity);
    }

    /// <summary>
    /// Authenticates admin API requests: the bearer token when there is one (never falling back to a cookie), else the
    /// session the default scheme found. Challenges and refusals answer problem details, not a sign-in redirect.
    /// </summary>
    internal sealed class Handler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Bearer(Request) is { } presented)
            {
                if (presented.StartsWith(ApiTokenAuth.Prefix, StringComparison.Ordinal) &&
                    await ApiTokenAuth.CheckAsync(Context, presented, Context.RequestAborted) is { } token)
                {
                    return AuthenticateResult.Success(new AuthenticationTicket(PrincipalFor(token), AgentAuth.Scheme));
                }

                Context.Items[RefusedItem] = true;
                return AuthenticateResult.Fail("The bearer token isn't a working HomePort API token.");
            }

            var session = await Context.AuthenticateAsync(CompatAuthenticationHandler.SchemeName);
            return session.Succeeded
                ? AuthenticateResult.Success(new AuthenticationTicket(session.Principal!, AgentAuth.Scheme))
                : AuthenticateResult.NoResult();
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            var (code, message) = !Context.Items.ContainsKey(RefusedItem)
                ? ("auth.required", "Send an API token as Authorization: Bearer hp_..., or sign in as an Admin.")
                : ApiTokenAuth.EndedAs(Context) switch
                {
                    ApiTokenAuth.Ended.Revoked => ("auth.token-revoked", "The token was revoked."),
                    ApiTokenAuth.Ended.Expired => ("auth.token-expired", "The token has expired."),
                    _ => ("auth.token-refused", "The token was refused: it's unknown, not allowed from this address, its Admin can't sign in any more, or this address sent too many refused tokens."),
                };
            return AdminProblem.WriteAsync(Context, StatusCodes.Status401Unauthorized, code, message);
        }

        protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
        {
            var (code, message) = Context.Items.TryGetValue(ForbiddenItem, out var value) && value is (string c, string m)
                ? (c, m)
                : ("auth.forbidden", "You can't do this.");
            if (CallerFrom(Context.User) is { IsToken: true } token)
            {
                // A token reaching past its scopes is worth an admin's attention (a confused agent, or a stolen token).
                await AdminApiRefusals.RecordAsync(Context, token, message);
            }

            await AdminProblem.WriteAsync(Context, StatusCodes.Status403Forbidden, code, message);
        }
    }

    /// <summary>The matched route's pattern (never the raw path, which could carry anything the caller typed).</summary>
    internal static string RoutePattern(HttpContext http) =>
        http.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } raw } ? "/" + raw.TrimStart('/') : "(unmatched)";
}

/// <summary>
/// What an admin API endpoint needs: a scope (from a token), a level (from a session) and its risk.
/// <see cref="OwnItems"/>: it changes owned items, so a trusted token needs no <c>config:apply</c> for it
/// (<see cref="ApiTokenTrust"/>).
/// </summary>
internal sealed record AdminApiAccess(string Scope, int Level, AdminRisk Risk, bool OwnItems = false) : IAuthorizationRequirement
{
    /// <summary>Other scopes that do as well as <see cref="Scope"/>.</summary>
    public IReadOnlyList<string> Or { get; init; } = [];
}

/// <summary>Decides <see cref="AdminApiAccess"/> for the authenticated caller.</summary>
internal sealed class AdminApiAccessHandler : AuthorizationHandler<AdminApiAccess>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminApiAccess requirement)
    {
        if (AgentAuth.CallerFrom(context.User) is not { } caller)
        {
            // Not authenticated (401), or a signed-in person below Co-Admin (403).
            Forbidden(context, "auth.forbidden", "Only Admins and Co-Admins can use the admin API.");
            return Task.CompletedTask;
        }

        if (caller.IsToken)
        {
            var trustedInstead = requirement.OwnItems && caller.Trusted && requirement.Scope == AgentScopes.ConfigApply;
            if (requirement.Scope != AgentScopes.AnyToken && !trustedInstead && !caller.Scopes!.Contains(requirement.Scope) && !requirement.Or.Any(caller.Scopes.Contains))
            {
                Forbidden(context, "auth.scope", $"This token doesn't have the {requirement.Scope} scope.");
            }
            else if (requirement.Risk == AdminRisk.High && !caller.Scopes!.Contains(AgentScopes.AdminHigh))
            {
                Forbidden(context, "auth.high-risk", $"This change is High risk: it needs a token with {AgentScopes.AdminHigh}, which an Admin makes on the API tokens page.");
            }
            else
            {
                context.Succeed(requirement);
            }
        }
        else if (!GroupLevels.Allows(caller.GroupId, requirement.Level))
        {
            Forbidden(context, "auth.level", requirement.Level == GroupLevels.Admin ? "Only Admins can do this." : "Only Admins and Co-Admins can do this.");
        }
        else
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }

    private void Forbidden(AuthorizationHandlerContext context, string code, string message)
    {
        if (context.Resource is HttpContext http)
        {
            http.Items[AgentAuth.ForbiddenItem] = (code, message);
        }

        context.Fail(new AuthorizationFailureReason(this, message));
    }
}

internal static class AdminApiAccessExtensions
{
    /// <summary>The header a session's write must carry its antiforgery token in (never a form field).</summary>
    public const string AntiforgeryHeader = "RequestVerificationToken";

    /// <summary>
    /// Every <c>/api/admin/v1</c> endpoint calls this once: the token scope it needs, the lowest group a session needs
    /// (Co-Admin unless said), and its risk (High needs <see cref="AgentScopes.AdminHigh"/> from a token). Also applies
    /// the rate limits, and for writes by a session, the antiforgery check. The scope and risk show in the OpenAPI
    /// document as <c>x-homeport-scope</c> and <c>x-homeport-risk</c>.
    /// </summary>
    public static TBuilder RequireAdminApi<TBuilder>(this TBuilder builder, string scope, int level = GroupLevels.CoAdmin, AdminRisk risk = AdminRisk.Normal,
        bool ownItems = false, params IReadOnlyList<string> or)
        where TBuilder : IEndpointConventionBuilder
    {
        var access = new AdminApiAccess(scope, level, risk, ownItems) { Or = or };
        builder.WithMetadata(access);
        builder.RequireAuthorization(policy => policy.AddAuthenticationSchemes(AgentAuth.Scheme).AddRequirements(access));
        builder.RequireRateLimiting(AdminApiRateLimits.Policy);
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) &&
                AgentAuth.CallerFrom(http.User) is { IsToken: false } &&
                (!http.Request.Headers.ContainsKey(AntiforgeryHeader) ||
                 !await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http)))
            {
                return AdminProblem.Result(StatusCodes.Status403Forbidden, "auth.antiforgery",
                    "Changes with a session cookie need the antiforgery token in the RequestVerificationToken header. Scripts and agents use an API token instead.");
            }

            var result = await next(context);
            // A token refused by the change itself (someone else's item, another token to revoke, its own end) is audited like
            // a refused scope, after the change was rolled back. An idempotency key has sent the answer already (and
            // hands back an empty result), so its status says.
            var refused = result switch
            {
                Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult { StatusCode: StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden } problem => problem.ProblemDetails.Title ?? "refused",
                Microsoft.AspNetCore.Http.HttpResults.EmptyHttpResult when http.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden => "refused",
                _ => null,
            };
            if (refused is not null && AgentAuth.CallerFrom(http.User) is { IsToken: true } token)
            {
                await AdminApiRefusals.RecordAsync(http, token, refused);
            }

            return result;
        });
        return builder;
    }
}
