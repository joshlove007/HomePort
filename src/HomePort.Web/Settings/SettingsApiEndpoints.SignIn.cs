using System.ComponentModel;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.SelfService;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>
/// How people sign in: the sign-in page, the directory, its groups, and recovery and sign-up. Admins only, and a token needs
/// <see cref="AgentScopes.SigninWrite"/> (<see cref="SignInChanges"/>). Single sign-on has a file of its own.
/// </summary>
internal static partial class SettingsApiEndpoints
{
    internal class SignInArea
    {
        /// <summary><c>classic</c>, <c>sso_first</c> or <c>sso_only</c>.</summary>
        public string? Layout { get; set; }

        public string? Title { get; set; }

        public string? Text { get; set; }

        public string? ResetUrl { get; set; }

        public string? ResetText { get; set; }

        public string? ForgotUsernameUrl { get; set; }

        public string? ForgotUsernameText { get; set; }

        public string? RegisterUrl { get; set; }

        public string? RegisterText { get; set; }

        /// <summary>Open those links in a new tab.</summary>
        public bool NewTab { get; set; }

        /// <summary>How long a session lasts with "Remember me", 1 to 365.</summary>
        public int RememberMeDays { get; set; }

        public bool RememberMeDefault { get; set; }

        /// <summary>Failed attempts before a lockout, 1 to 100.</summary>
        public int MaxLoginAttempts { get; set; }

        /// <summary>How long a lockout lasts, in milliseconds.</summary>
        public int LockoutMs { get; set; }

        public bool MatchUserAgent { get; set; }

        public bool MatchUserIp { get; set; }

        /// <summary>Null is automatic: on while HomePort has a cookie domain.</summary>
        public bool? OrganizrCookieForwardAuthOnly { get; set; }

        public bool OrganizrCookieHostOnly { get; set; }

        public bool RetireLegacySessionCookie { get; set; }

        /// <summary>Other hosts the sign-in page may send people back to: <c>app.example.com</c> or <c>*.example.com</c>.</summary>
        public List<string>? ReturnHosts { get; set; }
    }

    internal sealed class SignInChange : SignInArea, IConfirmed
    {
        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal class DirectoryArea : IWithSecrets
    {
        public bool Enabled { get; set; }

        /// <summary>Whose passwords count: <c>internal</c> (HomePort's), <c>external</c> (the directory's) or <c>both</c>.</summary>
        public string? Mode { get; set; }

        /// <summary><c>ldap://host[:port]</c> or <c>ldaps://host[:port]</c>.</summary>
        public List<string>? Hosts { get; set; }

        public string? UserPrefix { get; set; }

        public string? UserSuffix { get; set; }

        /// <summary>The account for lookups.</summary>
        public string? BindUsername { get; set; }

        /// <summary>Whether its password is stored.</summary>
        [ReadOnly(true)]
        public bool BindPasswordSet { get; set; }

        /// <summary>LDAPS. A token can't turn it off.</summary>
        public bool UseSsl { get; set; }

        /// <summary>A token can't turn it off.</summary>
        public bool UseStartTls { get; set; }

        public string? BaseDn { get; set; }

        /// <summary><c>activeDirectory</c>, <c>openLdap</c> or <c>freeIpa</c>.</summary>
        public string? DirectoryType { get; set; }

        /// <summary>A token can't turn it off.</summary>
        public bool VerifyCertificate { get; set; }

        [JsonIgnore]
        public Dictionary<string, DateTime> SecretsSet { get; init; } = [];
    }

    /// <summary>A change that may end in admin rights for people.</summary>
    internal interface IGivesAdminRights
    {
        /// <summary>Confirms that the change may give people admin rights; without it, such a change is refused with who gets them.</summary>
        bool GiveAdminRights { get; }
    }

    internal sealed class DirectoryChange : DirectoryArea, IConfirmed, IGivesAdminRights, IChangesWhoSignsIn
    {
        /// <summary>Write-only; empty removes it. Needs <c>secrets:write</c>. Send it again when the servers change.</summary>
        public string? BindPassword { get; set; }

        /// <summary>Confirms that the change may decide who signs in; without it, using the directory for passwords or pointing it somewhere else is refused.</summary>
        public bool ChangesWhoSignsIn { get; set; }

        /// <summary>Confirms that the change may give people admin rights; without it, such a change is refused with who gets them.</summary>
        public bool GiveAdminRights { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal class DirectoryGroupsArea
    {
        public bool Enabled { get; set; }

        /// <summary>Directory group (its name or DN) to HomePort group id. A change sends the whole list.</summary>
        public Dictionary<string, int>? Mappings { get; set; }

        /// <summary>Also count groups people are in through other groups.</summary>
        public bool NestedGroups { get; set; }

        /// <summary>For people no mapping matches; null keeps their group.</summary>
        public int? DefaultGroupId { get; set; }

        /// <summary>Refuse people no mapping matches.</summary>
        public bool DenyWhenNoMatch { get; set; }

        /// <summary>The group of people no mapping matches: null is the one they have, and a number above all groups none at all.</summary>
        [JsonIgnore]
        public int? EveryoneElse => DenyWhenNoMatch ? int.MaxValue : DefaultGroupId;
    }

    internal sealed class DirectoryGroupsChange : DirectoryGroupsArea, IConfirmed, IGivesAdminRights
    {
        /// <summary>Confirms that the change may give people admin rights; without it, such a change is refused with who gets them.</summary>
        public bool GiveAdminRights { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal class RecoveryArea : IWithSecrets
    {
        /// <summary>"Forgot password?" emails a link to people with a HomePort password.</summary>
        public bool RecoveryEnabled { get; set; }

        /// <summary>Admins and Co-Admins may reset theirs by email too.</summary>
        public bool RecoveryForAdmins { get; set; }

        public string? RecoveryText { get; set; }

        /// <summary><c>off</c>, <c>open</c> or <c>password</c>.</summary>
        public string? Registration { get; set; }

        /// <summary>The group new accounts join; null for the default one.</summary>
        public int? RegistrationGroupId { get; set; }

        /// <summary>The same with the default one's number.</summary>
        [JsonIgnore]
        public int? NewAccountsJoin { get; init; }

        public bool RegistrationVerifyEmail { get; set; }

        /// <summary>Whether a registration password is stored.</summary>
        [ReadOnly(true)]
        public bool RegistrationPasswordSet { get; set; }

        /// <summary>Where directory accounts change their password; empty for none.</summary>
        public string? PasswordPortalUrl { get; set; }

        public string? PasswordPortalName { get; set; }

        /// <summary>A path on it, like the other two: <c>/forgot</c>.</summary>
        public string? PasswordPortalForgot { get; set; }

        public string? PasswordPortalChange { get; set; }

        public string? PasswordPortalRegister { get; set; }

        /// <summary>Warn this many days before a directory password expires; 0 is off.</summary>
        public int PasswordExpiryNoticeDays { get; set; }

        [JsonIgnore]
        public Dictionary<string, DateTime> SecretsSet { get; init; } = [];
    }

    internal sealed class RecoveryChange : RecoveryArea, IConfirmed
    {
        /// <summary>Write-only; empty removes it. Needs <c>secrets:write</c>.</summary>
        public string? RegistrationPassword { get; set; }

        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    private static void MapSignIn(RouteGroupBuilder settings)
    {
        MapSignIn<SignInArea, SignInChange>(settings, "sign-in", "the sign-in page, sessions and lockouts (High risk to change, except what the page says)",
            ReadSignInAsync, SaveSignInAsync, readsFiles: true, "changing how sign-in and sessions work", saved: ReloadGateAsync);
        MapSignIn<DirectoryArea, DirectoryChange>(settings, "directory", "the directory (LDAP) HomePort checks passwords with (High risk to change)",
            ReadDirectoryAsync, SaveDirectoryAsync, "changing the directory", ["bindPassword"], ReloadGateAsync);
        MapSignIn<DirectoryGroupsArea, DirectoryGroupsChange>(settings, "directory-groups", "which groups people get from the directory (High risk where it gives admin rights or lets more people in)",
            ReadDirectoryGroupsAsync, SaveDirectoryGroupsAsync, "changing who the directory's groups let in or make an Admin");
        MapSignIn<RecoveryArea, RecoveryChange>(settings, "recovery", "password reset and sign-up (High risk to let more people do something)",
            ReadRecoveryAsync, SaveRecoveryAsync, "changing who can get an account or a new password", ["registrationPassword"]);
    }

    private static void MapSignIn<T, TBody>(RouteGroupBuilder settings, string area, string what, Func<AdminCall, CancellationToken, Task<T>> read, Save<T, TBody> save,
        string confirms, string[]? secrets = null, Func<AdminCall, CancellationToken, Task>? saved = null)
        where T : class
        where TBody : class, T, IConfirmed =>
        MapSignIn<T, TBody>(settings, area, what, read, (_, call, before, next, body, cancel) => save(call, before, next, body, cancel), readsFiles: false, confirms, secrets, saved);

    private delegate Task<AdminError?> SaveWithFiles<in T, in TBody>(SecretFiles files, AdminCall call, T before, T next, TBody body, CancellationToken cancellationToken);

    /// <param name="readsFiles">Reads the providers' secret files before the write lock, for a change that may send people to one.</param>
    private static void MapSignIn<T, TBody>(RouteGroupBuilder settings, string area, string what, Func<AdminCall, CancellationToken, Task<T>> read, SaveWithFiles<T, TBody> save, bool readsFiles,
        string confirms, string[]? secrets = null, Func<AdminCall, CancellationToken, Task>? saved = null)
        where T : class
        where TBody : class, T, IConfirmed
    {
        var rules = new Rules(AgentScopes.SigninWrite, confirms, secrets ?? [], saved);
        DescribeGet<T>(settings.MapGet("/" + area, (AdminCall call, CancellationToken cancellationToken) => GetAsync(call, read, cancellationToken)), area, what, GroupLevels.Admin);
        DescribePatch<T, TBody>(settings.MapPatch("/" + area,
            (AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken) =>
            {
                var files = SecretFiles.UnknownCount;
                return PatchAsync<T, TBody>(call, request, ifMatch, area, read, (caller, before, next, body, cancel) => save(files, caller, before, next, body, cancel), rules, cancellationToken,
                    readsFiles ? async (_, _, cancel) => files = await SignInMethods.PrepareSaveAsync(call.Services, cancel) : null);
            }), area, what, rules.Write, GroupLevels.Admin);
    }

    // Where the Organizr cookie goes decides which gated apps sign in with the handshake.
    private static Task ReloadGateAsync(AdminCall call, CancellationToken cancellationToken) => call.Services.GetRequiredService<GateConfig>().ReloadAsync(cancellationToken);

    /// <summary>
    /// Refuses a change that gives people admin rights (<paramref name="question"/> says who, as the page asks it) unless the
    /// caller says that's meant. A token needs <c>admin:high</c> either way, and hears that first.
    /// </summary>
    private static AdminError? AdminRights(AdminCall call, string? question, IGivesAdminRights body) =>
        question is null ? null
            : Loosening(call) ?? HighRiskSignIn(call) ?? (body.GiveAdminRights ? null : new AdminError(StatusCodes.Status409Conflict,
                (call.Allows(AgentScopes.Read) ? question.TrimEnd('.') + "." : "This gives people admin rights.") + " Send giveAdminRights: true with the change if that's meant.",
                Code: "signin.gives-admin-rights"));

    /// <summary>The same for a change to who says who somebody is: <paramref name="names"/>, where a sign-in is checked.</summary>
    private static AdminError? WhoSignsIn(AdminCall call, List<string> names, IChangesWhoSignsIn body) =>
        names.Count == 0 ? null
            : Loosening(call) ?? HighRiskSignIn(call) ?? (body.ChangesWhoSignsIn ? null : new AdminError(StatusCodes.Status409Conflict,
                (call.Allows(AgentScopes.Read) ? $"This changes who says who somebody is at sign-in: {string.Join(", ", names)}." : "This changes who says who somebody is at sign-in.") +
                " Send changesWhoSignsIn: true with the change if that's meant.", Code: "signin.changes-who-signs-in"));

    // Only notes it.
    private static AdminError? Loosening(AdminCall call)
    {
        if (call.AsksAsLoosening is { } asked)
        {
            asked.Value = true;
        }

        return null;
    }

    private static AdminError? HighRiskSignIn(AdminCall call) =>
        call.HighRisk("Changing how people sign in", "This change to how people sign in is High risk: it needs a token with admin:high, or a person.");

    private static async Task<SignInArea> ReadSignInAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        return new SignInArea
        {
            Layout = saved.Layout,
            Title = saved.Title ?? string.Empty,
            Text = saved.Text ?? string.Empty,
            ResetUrl = ShownUrl(saved.ResetUrl),
            ResetText = saved.ResetText ?? string.Empty,
            ForgotUsernameUrl = ShownUrl(saved.ForgotUsernameUrl),
            ForgotUsernameText = saved.ForgotUsernameText ?? string.Empty,
            RegisterUrl = ShownUrl(saved.RegisterUrl),
            RegisterText = saved.RegisterText ?? string.Empty,
            NewTab = saved.NewTab,
            RememberMeDays = saved.RememberMeDays,
            RememberMeDefault = saved.RememberMeDefault,
            MaxLoginAttempts = saved.MaxLoginAttempts,
            LockoutMs = saved.LockoutMs,
            MatchUserAgent = saved.MatchUserAgent,
            MatchUserIp = saved.MatchUserIp,
            OrganizrCookieForwardAuthOnly = saved.OrganizrCookieForwardAuthOnly,
            OrganizrCookieHostOnly = saved.OrganizrCookieHostOnly,
            RetireLegacySessionCookie = saved.RetireLegacySessionCookie,
            ReturnHosts = [.. saved.ReturnHosts],
        };
    }

    private static async Task<AdminError?> SaveSignInAsync(SecretFiles files, AdminCall call, SignInArea before, SignInArea next, SignInChange body, CancellationToken cancellationToken)
    {
        // Only what's different is checked, so an old value that isn't allowed any more doesn't block a change to something else.
        if ((next.Layout == before.Layout ? null : OneOf("layout", next.Layout, SigninSettings.LayoutClassic, SigninSettings.LayoutSsoFirst, SigninSettings.LayoutSsoOnly))
            is { } layout)
        {
            return layout;
        }

        foreach (var (field, now, then) in new[]
        {
            ("resetUrl", before.ResetUrl, next.ResetUrl), ("forgotUsernameUrl", before.ForgotUsernameUrl, next.ForgotUsernameUrl), ("registerUrl", before.RegisterUrl, next.RegisterUrl),
        })
        {
            if (now != then && !string.IsNullOrWhiteSpace(then) && WebAddress(then) is null)
            {
                return ApiBody.FieldError(field, $"{field} is an http:// or https:// address without a user name or password, or empty for no link.");
            }
        }

        if ((next.RememberMeDays != before.RememberMeDays && next.RememberMeDays is < 1 or > 365 ? ApiBody.FieldError("rememberMeDays", "rememberMeDays is between 1 and 365.")
            : next.MaxLoginAttempts != before.MaxLoginAttempts && next.MaxLoginAttempts is < 1 or > 100 ? ApiBody.FieldError("maxLoginAttempts", "maxLoginAttempts is between 1 and 100.")
            : next.LockoutMs != before.LockoutMs && next.LockoutMs < 0 ? ApiBody.FieldError("lockoutMs", "lockoutMs is 0 or more.")
            : null) is { } range)
        {
            return range;
        }

        List<string> hosts = [.. (next.ReturnHosts ?? []).Select(host => host?.Trim() ?? string.Empty)];
        if (hosts.Except(before.ReturnHosts!).FirstOrDefault(host => !IsReturnHost(host)) is not null)
        {
            return ApiBody.FieldError("returnHosts", "Each one is a host name such as app.example.com or *.example.com, without https:// or a path.");
        }

        var store = Store(call);
        var signin = await store.GetCheckedAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        signin.Layout = next.Layout!;
        signin.Title = Kept(signin.Title, before.Title, next.Title);
        signin.Text = Kept(signin.Text, before.Text, next.Text);
        signin.ResetUrl = Kept(signin.ResetUrl, before.ResetUrl, next.ResetUrl?.Trim());
        signin.ResetText = Kept(signin.ResetText, before.ResetText, next.ResetText);
        signin.ForgotUsernameUrl = Kept(signin.ForgotUsernameUrl, before.ForgotUsernameUrl, next.ForgotUsernameUrl?.Trim());
        signin.ForgotUsernameText = Kept(signin.ForgotUsernameText, before.ForgotUsernameText, next.ForgotUsernameText);
        signin.RegisterUrl = Kept(signin.RegisterUrl, before.RegisterUrl, next.RegisterUrl?.Trim());
        signin.RegisterText = Kept(signin.RegisterText, before.RegisterText, next.RegisterText);
        signin.NewTab = next.NewTab;
        signin.RememberMeDays = next.RememberMeDays;
        signin.RememberMeDefault = next.RememberMeDefault;
        signin.MaxLoginAttempts = next.MaxLoginAttempts;
        signin.LockoutMs = next.LockoutMs;
        signin.MatchUserAgent = next.MatchUserAgent;
        signin.MatchUserIp = next.MatchUserIp;
        signin.OrganizrCookieForwardAuthOnly = next.OrganizrCookieForwardAuthOnly;
        signin.OrganizrCookieHostOnly = next.OrganizrCookieHostOnly;
        signin.RetireLegacySessionCookie = next.RetireLegacySessionCookie;
        signin.ReturnHosts = hosts;
        var ldap = await store.GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        return await SigninSettingsAdmin.SaveAsync(call, signin, ldap, SecretStore.Masked, null, SigninSettingsPage.ReenterBindPassword, static _ => { }, cancellationToken, files);
    }

    private static async Task<DirectoryArea> ReadDirectoryAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var secrets = await SecretsSetAsync(call, [LdapSettings.BindPasswordSecret], cancellationToken);
        return new DirectoryArea
        {
            Enabled = saved.Enabled,
            Mode = saved.Mode,
            Hosts = [.. saved.Hosts.Select(WithoutLogin)],
            UserPrefix = saved.UserPrefix,
            UserSuffix = saved.UserSuffix,
            BindUsername = saved.BindUsername,
            BindPasswordSet = secrets.Count > 0,
            UseSsl = saved.UseSsl,
            UseStartTls = saved.UseStartTls,
            BaseDn = saved.BaseDn,
            DirectoryType = saved.DirectoryType,
            VerifyCertificate = saved.VerifyCertificate,
            SecretsSet = secrets,
        };
    }

    private static async Task<AdminError?> SaveDirectoryAsync(AdminCall call, DirectoryArea before, DirectoryArea next, DirectoryChange body, CancellationToken cancellationToken)
    {
        if (((next.Mode == before.Mode ? null : OneOf("mode", next.Mode, LdapSettings.Internal, LdapSettings.Both, LdapSettings.External))
            ?? (next.DirectoryType == before.DirectoryType ? null : OneOf("directoryType", next.DirectoryType, "activeDirectory", "openLdap", "freeIpa"))) is { } invalid)
        {
            return invalid;
        }

        List<string> hosts = [.. (next.Hosts ?? []).Select(host => host?.Trim() ?? string.Empty)];
        if (hosts.Except(before.Hosts!).Any(host => !IsDirectoryHost(host)))
        {
            return ApiBody.FieldError("hosts", "Each one is a directory server: a host name, ldap://host or ldaps://host, with a port if it needs one.");
        }

        var store = Store(call);
        var stored = await store.GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var ldap = await store.GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        ldap.Enabled = next.Enabled;
        ldap.Mode = next.Mode!;
        ldap.Hosts = hosts.SequenceEqual(before.Hosts!) ? ldap.Hosts : hosts;
        ldap.UserPrefix = next.UserPrefix ?? string.Empty;
        ldap.UserSuffix = next.UserSuffix ?? string.Empty;
        ldap.BindUsername = next.BindUsername ?? string.Empty;
        ldap.UseSsl = next.UseSsl;
        ldap.UseStartTls = next.UseStartTls;
        ldap.BaseDn = next.BaseDn ?? string.Empty;
        ldap.DirectoryType = next.DirectoryType!;
        ldap.VerifyCertificate = next.VerifyCertificate;
        if ((WhoSignsIn(call, SigninSettingsAdmin.ChangesWhoSignsIn(stored, ldap) ? ["the directory"] : [], body)
            ?? AdminRights(call, await SigninSettingsAdmin.QuestionAsync(call.Services, stored, ldap, body.BindPassword, cancellationToken), body)) is { } unasked)
        {
            return unasked;
        }

        var signin = await store.GetCheckedAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        return await SigninSettingsAdmin.SaveAsync(call, signin, ldap, body.BindPassword ?? SecretStore.Masked, null, SigninSettingsPage.ReenterBindPassword, static _ => { }, cancellationToken);
    }

    private static Task<int?> DefaultGroupAsync(AdminCall call, CancellationToken cancellationToken) =>
        call.Db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken);

    private static async Task<DirectoryGroupsArea> ReadDirectoryGroupsAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = (await Store(call).GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Groups;
        return new DirectoryGroupsArea
        {
            Enabled = saved.Enabled,
            Mappings = new(saved.Mappings),
            NestedGroups = saved.NestedGroups,
            DefaultGroupId = saved.DefaultGroupId,
            DenyWhenNoMatch = saved.DenyWhenNoMatch,
        };
    }

    private static async Task<AdminError?> SaveDirectoryGroupsAsync(
        AdminCall call, DirectoryGroupsArea before, DirectoryGroupsArea next, DirectoryGroupsChange body, CancellationToken cancellationToken)
    {
        var submitted = new DirectoryGroupSettings
        {
            Enabled = next.Enabled,
            Mappings = next.Mappings ?? [],
            NestedGroups = next.NestedGroups,
            DefaultGroupId = next.DefaultGroupId,
            DenyWhenNoMatch = next.DenyWhenNoMatch,
        };
        // A mapping that can't be saved is answered as that, before what it would give people.
        if (await DirectoryGroupsAdmin.ProblemAsync(call.Db, submitted, cancellationToken) is null)
        {
            var stored = (await Store(call).GetCheckedAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Groups;
            var question = DirectoryGroupsAdmin.NeedsConfirmation(stored, submitted)
                ? $"With this mapping, {DirectoryGroupsAdmin.PrivilegedPopulations(submitted)} at their next sign-in."
                : null;
            if (DirectoryGroupsAdmin.LetsMoreIn(stored, submitted))
            {
                Loosening(call);
            }

            if (AdminRights(call, question, body) is { } rights)
            {
                return rights;
            }
        }

        return await DirectoryGroupsAdmin.SaveAsync(call, submitted, body.GiveAdminRights, null, cancellationToken);
    }

    private static async Task<RecoveryArea> ReadRecoveryAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var saved = await Store(call).GetCheckedAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken);
        var secrets = await SecretsSetAsync(call, [SelfServiceSettings.RegistrationPasswordSecret], cancellationToken);
        return new RecoveryArea
        {
            RecoveryEnabled = saved.RecoveryEnabled,
            RecoveryForAdmins = saved.RecoveryForAdmins,
            RecoveryText = saved.RecoveryText,
            Registration = saved.Registration,
            RegistrationGroupId = saved.RegistrationGroupId,
            NewAccountsJoin = saved.RegistrationGroupId ?? await DefaultGroupAsync(call, cancellationToken),
            RegistrationVerifyEmail = saved.RegistrationVerifyEmail,
            RegistrationPasswordSet = secrets.Count > 0,
            PasswordPortalUrl = ShownUrl(saved.PasswordPortal.Url),
            PasswordPortalName = saved.PasswordPortal.Name,
            PasswordPortalForgot = saved.PasswordPortal.Forgot,
            PasswordPortalChange = saved.PasswordPortal.Change,
            PasswordPortalRegister = saved.PasswordPortal.Register,
            PasswordExpiryNoticeDays = saved.PasswordExpiryNoticeDays,
            SecretsSet = secrets,
        };
    }

    private static async Task<AdminError?> SaveRecoveryAsync(AdminCall call, RecoveryArea before, RecoveryArea next, RecoveryChange body, CancellationToken cancellationToken)
    {
        // The page only shows the field then.
        if (!string.IsNullOrEmpty(body.RegistrationPassword) && next.Registration != SelfServiceSettings.RegistrationPassword)
        {
            return ApiBody.FieldError("registrationPassword", "Only sign-up with a password uses it: set registration to password with it.");
        }

        var saved = await Store(call).GetCheckedAsync<SelfServiceSettings>(SelfServiceSettings.Section, cancellationToken);
        saved.RecoveryEnabled = next.RecoveryEnabled;
        saved.RecoveryForAdmins = next.RecoveryForAdmins;
        saved.RecoveryText = next.RecoveryText ?? string.Empty;
        saved.Registration = next.Registration ?? string.Empty;
        saved.RegistrationGroupId = next.RegistrationGroupId;
        saved.RegistrationVerifyEmail = next.RegistrationVerifyEmail;
        saved.PasswordPortal.Url = Kept(saved.PasswordPortal.Url, before.PasswordPortalUrl, next.PasswordPortalUrl) ?? string.Empty;
        saved.PasswordPortal.Name = next.PasswordPortalName ?? string.Empty;
        saved.PasswordPortal.Forgot = next.PasswordPortalForgot ?? string.Empty;
        saved.PasswordPortal.Change = next.PasswordPortalChange ?? string.Empty;
        saved.PasswordPortal.Register = next.PasswordPortalRegister ?? string.Empty;
        saved.PasswordExpiryNoticeDays = next.PasswordExpiryNoticeDays;
        return await SelfServiceAdmin.SaveAsync(call.Services, call.Caller, saved, body.RegistrationPassword ?? SecretStore.Masked,
            cancel => SignInChanges.ConfirmAsync(call, null, "recovery-settings-code", cancel));
    }

    private static AdminError? OneOf(string field, string? value, string first, string second, string third) =>
        value == first || value == second || value == third ? null : ApiBody.FieldError(field, $"{field} is {first}, {second} or {third}.");

    /// <summary>What's stored, unless the change says something else than what was shown for it.</summary>
    private static string? Kept(string? stored, string? shown, string? next) => next == shown ? stored : next;

    /// <summary>An address as it's shown: without a user name and password, which only an import or a hand edit can have left in it.</summary>
    private static string ShownUrl(string? address) =>
        string.IsNullOrEmpty(address) ? string.Empty
        : Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.Host.Length > 0 ? address
        : WithoutLogin(address);

    private static Uri? WebAddress(string address) =>
        Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        uri.UserInfo.Length == 0 && !address.Any(char.IsControl) && uri.HasValidHost() ? uri : null;

    private static bool IsReturnHost(string host) => Uri.CheckHostName(host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host) != UriHostNameType.Unknown;

    private static bool IsDirectoryHost(string host) =>
        host.Length > 0 && !host.Contains(',', StringComparison.Ordinal) && !host.Any(char.IsControl) &&
        Uri.TryCreate(host.Contains("://", StringComparison.Ordinal) ? host : "ldap://" + host, UriKind.Absolute, out var uri) && uri.Scheme is "ldap" or "ldaps" &&
        uri.UserInfo.Length == 0 && uri.Host.Length > 0 && uri.PathAndQuery is "" or "/" && uri.Fragment.Length == 0;
}
