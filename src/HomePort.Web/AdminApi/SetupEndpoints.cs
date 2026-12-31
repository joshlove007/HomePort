using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.AdminApi;

/// <summary>
/// <c>POST /api/admin/v1/setup</c>: a fresh install's first Admin (and optionally an agent token) in one call, with the
/// setup token (<see cref="SetupToken"/>) as the bearer. Only while no Admin exists, only from loopback, private or
/// allowed addresses, at most <see cref="AdminApiRateLimits.SetupCalls"/> calls per address in 15 minutes. Once it
/// worked, the token is dead.
/// </summary>
internal static partial class SetupEndpoints
{
    internal sealed record SetupAdmin(string? Username, string? Email, string? Password, string? PasswordFile);

    /// <param name="Kind"><c>agent</c> (the default) or <c>service</c>, a service integration such as Rigging.</param>
    /// <param name="OwnerScope">Whose items the token may change (<c>rigging</c> or <c>external</c>); a service token must say.</param>
    internal sealed record SetupAgentToken(string? AgentName, IReadOnlyList<string>? Scopes, int? Days, string? AllowedNetworks, string? Kind = null, string? OwnerScope = null);

    /// <param name="PortalMode"><c>full</c> (the default) or <c>front-door</c>: how HomePort is used (<see cref="Tabs.PortalMode"/>).</param>
    internal sealed record SetupRequest(SetupAdmin? Admin, SetupAgentToken? AgentToken, string? PortalMode = null);

    internal sealed record SetupAdminView(int Id, string Username);

    internal sealed record SetupTokenView(int Id, string Name, string Token, DateTime Expires, IReadOnlyList<string> Scopes);

    internal sealed record SetupResult(SetupAdminView Admin, string SignIn, SetupTokenView? AgentToken, IReadOnlyList<string> Next);

    /// <summary>The largest setup body: a name, an email, a password and a token request fit many times over.</summary>
    internal const int BodyLimit = 16 * 1024;

    /// <summary>Marks the setup route, the one admin API route without <c>RequireAdminApi</c> (its own token is the check).</summary>
    internal sealed class SetupOnly
    {
        public static SetupOnly Instance { get; } = new();
    }

    public static void MapSetupEndpoint(this RouteGroupBuilder api) =>
        api.MapPost("/setup", SetupAsync)
            .WithMetadata(SetupOnly.Instance)
            // Read before the address and token checks (minimal APIs bind first), so it's kept small.
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(BodyLimit))
            .RequireRateLimiting(AdminApiRateLimits.SetupPolicy)
            .WithName("setup")
            .WithTags("Setup")
            .WithSummary("Create the first Admin (and an agent token) on a fresh install, with the one-time setup token")
            .WithDescription("Authorization: Bearer hps_... (the setup token from the container log or <data>/setup-token). Works once, " +
                             "only while no Admin exists, only from loopback or private addresses. The agent token is in the answer, once.")
            .Produces<SetupResult>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

    private static async Task<IResult> SetupAsync(HttpContext http, SetupRequest? request, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (result, error) = await TrySetupAsync(http, AgentAuth.Bearer(http.Request), request, cancellationToken);
        if (error is not null)
        {
            if (error.Code == TokenRefused)
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
            }

            return error.ToProblem();
        }

        return TypedResults.Created("/api/admin/v1/overview", result);
    }

    /// <summary>The code of a wrong, used or missing setup token, which callers word their own way.</summary>
    internal const string TokenRefused = "setup.token-refused";

    /// <summary>
    /// The setup call, for the API and the first-run form on the sign-in page: only from an address HomePort can vouch
    /// for, only while no Admin exists, only with the setup token (claimed for this call; released if the setup is
    /// refused, so a weak password can be tried again). Once it worked, the token is dead.
    /// </summary>
    internal static async Task<(SetupResult? Result, AdminError? Error)> TrySetupAsync(
        HttpContext http, string? presentedToken, SetupRequest? request, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var token = services.GetRequiredService<SetupToken>();
        var setup = services.GetRequiredService<SetupOptions>();
        var db = services.GetRequiredService<HomePortDb>();
        // Only an address HomePort can vouch for: behind a proxy it doesn't trust, or one that didn't name its client,
        // the address is the proxy's, which says nothing about where the caller is (it may be the internet).
        var address = ClientAddress.Verified(http);
        if (!setup.Accepts(address))
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden,
                "Setup is only accepted from this machine or the local network (HomePort__Setup__AllowFrom adds networks).", Code: "setup.address"));
        }

        if (!token.IsOpen || await db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin, cancellationToken))
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden,
                "Setup is closed: HomePort has an Admin, or the setup token ended (restart HomePort for a new one while there's no Admin). Use an API token instead.",
                Code: "setup.closed"));
        }

        if (!token.TryClaim(presentedToken))
        {
            LogRefused(services.GetRequiredService<ILogger<SetupToken>>(), address?.ToString() ?? "an unknown address");
            return (null, new AdminError(StatusCodes.Status401Unauthorized,
                "Send the setup token (hps_...) from the container log or the setup-token file as Authorization: Bearer.", Code: TokenRefused));
        }

        var completed = false;
        try
        {
            var (result, error) = await RunAsync(http, request, setup, db, cancellationToken);
            if (error is not null)
            {
                return (null, error);
            }

            completed = true;
            token.Complete();
            SetupTokenStartup.Forget(services.GetRequiredService<HomePortOptions>());
            return (result, null);
        }
        finally
        {
            if (!completed)
            {
                token.Release();
            }
        }
    }

    private static async Task<(SetupResult? Result, AdminError? Error)> RunAsync(
        HttpContext http, SetupRequest? request, SetupOptions setup, HomePortDb db, CancellationToken cancellationToken)
    {
        if (request?.Admin is not { } admin)
        {
            return (null, Invalid("admin", "Send the first Admin: {\"admin\": {\"username\": ..., \"password\" or \"passwordFile\": ...}}."));
        }

        var portalMode = Tabs.PortalMode.Parse(request.PortalMode);
        if (request.PortalMode is not null && portalMode is null)
        {
            return (null, Invalid("portalMode", "portalMode is full (the default) or front-door."));
        }

        var (password, passwordError) = await PasswordAsync(http, admin, setup, cancellationToken);
        if (passwordError is not null)
        {
            return (null, passwordError);
        }

        SetupResult? result = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            // Checked again inside the write transaction: two setups (or create-admin) racing can't both make the first Admin.
            if (await db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin, cancellationToken))
            {
                return new AdminError(StatusCodes.Status403Forbidden, "Setup is closed: HomePort has an Admin.", Code: "setup.closed");
            }

            if (admin.Username?.Any(char.IsControl) == true || admin.Email?.Any(char.IsControl) == true)
            {
                return Invalid("username", "The user name and email can't contain line breaks or other control characters.");
            }

            var time = http.RequestServices.GetRequiredService<TimeProvider>();
            var (user, refused) = await UserRules.CreateAsync(db, admin.Username, password, admin.Email, emailRequired: false, time, cancellationToken);
            if (refused is not null)
            {
                if (refused.Code == UserRules.UsernameRefused)
                {
                    return Invalid("username", refused.Message + ".");
                }

                // UserRules' messages can quote what was sent; the API never echoes it.
                return refused.Message.Contains("already taken", StringComparison.Ordinal)
                    ? new AdminError(StatusCodes.Status409Conflict, "That user name or email is already used by another account.", Code: "setup.name-taken")
                    : new AdminError(StatusCodes.Status422UnprocessableEntity, $"Check the user name and email: a user name of at most {UserRules.UsernameLimit} characters, a valid email of at most {UserRules.EmailLimit} or none.", Code: "setup.invalid-admin");
            }

            user!.GroupId = GroupLevels.Admin;
            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);

            var call = new AdminCall(http.RequestServices, new CurrentUser(user.Id, user.Username, GroupLevels.Admin, null), AdminVia.SetupToken);
            // The same words as admin create-admin, which the security alerts and the Overview read as a new Admin.
            AdminAudit.Add(call, "user.create", $"{AdminAudit.Describe("User", user.Id, user.Username)}: Admin");

            SetupTokenView? agentToken = null;
            if (request.AgentToken is { } wanted)
            {
                var kind = string.IsNullOrEmpty(wanted.Kind) ? ApiToken.KindAgent : wanted.Kind;
                if (kind is not (ApiToken.KindAgent or ApiToken.KindService))
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity,
                        "The setup call makes an agent or a service token (kind agent or service).", Code: "token.invalid-kind");
                }

                // Only a missing list gets the defaults: an explicit empty one is refused like anywhere else.
                var scopes = wanted.Scopes ?? (kind == ApiToken.KindService ? AdminTokenCommand.ServiceDefaults : AgentScopes.AgentDefaults);
                if (scopes.Contains(AgentScopes.AdminHigh))
                {
                    return new AdminError(StatusCodes.Status403Forbidden,
                        "admin:high can't be given at setup: the Admin makes it on the API tokens page.", Code: "token.high-needs-page");
                }

                var days = wanted.Days ?? (kind == ApiToken.KindService ? ApiTokensAdmin.ServiceDefaultDays : ApiTokensAdmin.AgentDefaultDays);
                var (created, tokenError) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(null, days, scopes)
                {
                    Kind = kind,
                    AgentName = wanted.AgentName,
                    OwnerScope = wanted.OwnerScope,
                    AllowedNetworks = wanted.AllowedNetworks,
                }, cancellationToken);
                if (tokenError is not null)
                {
                    return tokenError;
                }

                agentToken = new SetupTokenView(created!.Id, created.Name, created.Token, created.Expires, ApiTokenScopes.Parse(ApiTokenScopes.Format(scopes)));
            }

            if (portalMode is not null)
            {
                var store = new SettingsStore(db, time);
                var before = await Tabs.PortalMode.IsFrontDoorAsync(store, cancellationToken) ? Tabs.PortalMode.FrontDoor : Tabs.PortalMode.Full;
                if (portalMode != before)
                {
                    AdminAudit.Add(call, "config.update", Tabs.PortalMode.AuditText(before, portalMode));
                    await Tabs.PortalMode.SaveAsync(store, portalMode, cancellationToken);
                }
            }

            AdminAudit.Add(call, "setup.complete", $"{AdminAudit.Describe("User", user.Id, user.Username)} is the first Admin" +
                                                   (agentToken is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"; agent token {agentToken.Id}")));
            await db.SaveChangesAsync(cancellationToken);

            var publicUrl = http.RequestServices.GetRequiredService<HomePortOptions>().PublicUrl;
            result = new SetupResult(new SetupAdminView(user.Id, user.Username), SignInLink(publicUrl),
                agentToken,
                [
                    "Sign in and turn on two-factor sign-in at /account/security (High-risk changes ask you to confirm it's you).",
                    "Read GET /api/admin/v1/overview for what's left to set up.",
                    "Make more tokens, or revoke this one, at /admin/api-tokens.",
                ]);
            return null;
        }, cancellationToken);

        return (result, error);
    }

    /// <summary>
    /// The password from the body (over HTTPS, or from a local or private address) or from a file under
    /// <see cref="SetupOptions.PasswordFileFolder"/>. Never echoed, logged or audited.
    /// </summary>
    private static async Task<(string? Password, AdminError? Error)> PasswordAsync(HttpContext http, SetupAdmin admin, SetupOptions setup, CancellationToken cancellationToken)
    {
        string? password;
        if (!string.IsNullOrEmpty(admin.PasswordFile))
        {
            password = await ReadPasswordFileAsync(setup.PasswordFileFolder, admin.PasswordFile, cancellationToken);
            if (password is null)
            {
                return (null, Invalid("passwordFile", $"passwordFile must name a regular file of at most 1 KB in {setup.PasswordFileFolder} (a Docker secret)."));
            }
        }
        else
        {
            if (!http.Request.IsHttps && (ClientAddress.Verified(http) is not { } remote || !SetupOptions.IsLocal(remote)))
            {
                return (null, Invalid("password", "Send the password over HTTPS, or use passwordFile."));
            }

            password = admin.Password;
        }

        if (string.IsNullOrEmpty(password))
        {
            return (null, Invalid("password", "Give the Admin a password (password, or passwordFile naming a Docker secret)."));
        }

        return AdminCommands.PasswordProblem(password) is { } problem ? (null, Invalid("password", problem)) : (password, null);
    }

    // Scheme, host, port and path only: never user info or a query the setting may carry.
    private static string SignInLink(string? publicUrl) =>
        Uri.TryCreate(publicUrl?.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/') + "/signin?local=1"
            : "/signin?local=1";

    /// <summary>
    /// The first line of a regular file inside <paramref name="folder"/>, or null. No link anywhere below the folder
    /// is followed (a link could point outside it), and at most 1 KB is read. A path that doesn't make sense, or a file
    /// HomePort can't open, is null too.
    /// </summary>
    internal static async Task<string?> ReadPasswordFileAsync(string folder, string file, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadFirstLineAsync(folder, file, cancellationToken);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadFirstLineAsync(string folder, string file, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(file);
        if (!path.StartsWith(root, StringComparison.Ordinal))
        {
            return null;
        }

        // Every step from the folder down to the file must be a real directory or file, not a link.
        var step = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            step = Path.Combine(step, part);
            FileSystemInfo info = Directory.Exists(step) ? new DirectoryInfo(step) : new FileInfo(step);
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }
        }

        if (Directory.Exists(path))
        {
            return null;
        }

        // Pipes, sockets and devices have no length, and an empty file holds no password: neither is opened (opening a
        // pipe would wait for a writer, holding the setup token).
        if (new FileInfo(path).Length is 0 or > 1024)
        {
            return null;
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[1025];
        var read = 0;
        while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), cancellationToken) is var count and > 0)
        {
            read += count;
        }

        if (read > 1024)
        {
            return null;
        }

        // Only the first line, spaces and all: a second line couldn't be typed into the sign-in form.
        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        var end = text.AsSpan().IndexOfAny('\r', '\n');
        return end < 0 ? text : text[..end];
    }

    private static AdminError Invalid(string field, string message) =>
        new(StatusCodes.Status422UnprocessableEntity, message, Code: "setup.invalid-" + field.ToLowerInvariant());

    [LoggerMessage(EventId = 2503, Level = LogLevel.Warning, Message = "Setup call from {Address} refused: wrong or used setup token")]
    private static partial void LogRefused(ILogger logger, string address);
}
