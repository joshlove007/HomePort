using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using static HomePort.Web.Settings.SettingsApiEndpoints;

namespace HomePort.Web.Settings;

/// <summary>What a token with admin:high may do with one field about signing in.</summary>
internal enum TokenMay
{
    /// <summary>Anything the field allows. Some of it also asks for <c>giveAdminRights</c> or <c>changesWhoSignsIn</c>.</summary>
    Change,

    /// <summary>Only make it stricter; the rest is for a person.</summary>
    Tighten,

    /// <summary>Nothing: it's for a person.</summary>
    Nothing,
}

/// <param name="Loosens">For <see cref="TokenMay.Tighten"/>: whether a change from the first to the second asks for less. Null where the save decides it.</param>
/// <param name="Harmless">Says nothing about who gets in, how, or where people are sent, so several changes may share one alert, whatever they change.</param>
internal sealed record TokenField(string Name, TokenMay May, Func<object, object, bool>? Loosens = null, bool Harmless = false)
{
    /// <summary>
    /// Whether a change that's allowed from the first to the second protects less than before. Null: when the save asks for it to
    /// be confirmed as a loosening (<see cref="AdminCall.AsksAsLoosening"/>), and never for one a token can only tighten.
    /// </summary>
    public Func<object, object, bool>? Weakens { get; init; }

    /// <summary>For a number that <see cref="Weakens"/> is about: how weak it is, higher is weaker.</summary>
    public Func<object, long>? Level { get; init; }

    /// <summary>What counts of it, where the same can be written in several ways. Null: the value as it is.</summary>
    public Func<object, object?>? Compared { get; init; }
}

/// <summary>
/// What a token may do with each field about signing in, decided in one place. The line: nothing that changes whose word about
/// a sign-in HomePort takes, what an Admin needs to get in, or that guessing is stopped. A field that isn't here is refused, so
/// a new one needs a decision first.
/// <para>
/// The settings API is the only way a token gets to these. <c>PUT /api/v2/config</c> refuses them from the API key and from tokens,
/// except what it asks nobody about (<see cref="ConfigUpdate.NeedsProof"/>): the sign-in page's layout and words and the automatic
/// redirect. There's no import or restore for a token.
/// </para>
/// </summary>
internal static class TokenFields
{
    /// <summary>A shorter lockout than this hardly is one.</summary>
    public const int ShortestLockoutMs = 60_000;

    private const string Directory = "directory";
    private const string SingleSignOn = "single-sign-on";

    /// <summary>What can say who somebody is at sign-in.</summary>
    public static IReadOnlyList<string> Parts { get; } = [Directory, SingleSignOn];

    // The fields of those that don't decide who signs in. Any other does, a new one too.
    private static readonly HashSet<string> DecideNothing =
    [
        nameof(SingleSignOnArea.AutoRedirect), nameof(SingleSignOnArea.AutoRedirectProvider), nameof(SingleSignOnProviderArea.SignOutAtProvider),
        nameof(SingleSignOnProviderArea.BackChannelLogout), nameof(SingleSignOnProviderArea.FrontChannelLogout), nameof(SingleSignOnProviderArea.RecheckHours),
    ];

    public static IReadOnlyDictionary<Type, IReadOnlyList<TokenField>> Areas { get; } = new Dictionary<Type, IReadOnlyList<TokenField>>
    {
        [typeof(SignInArea)] =
        [
            .. Harmless(nameof(SignInArea.Title), nameof(SignInArea.Text), nameof(SignInArea.ResetText), nameof(SignInArea.ForgotUsernameText), nameof(SignInArea.RegisterText),
                nameof(SignInArea.NewTab), nameof(SignInArea.RememberMeDefault)),
            .. Free(nameof(SignInArea.Layout)),
            // Another page for people to go to with their user name or password.
            Link(nameof(SignInArea.ResetUrl), area => area.ResetUrl), Link(nameof(SignInArea.ForgotUsernameUrl), area => area.ForgotUsernameUrl), Link(nameof(SignInArea.RegisterUrl), area => area.RegisterUrl),
            // Both numbers have a highest value, so neither switches anything off.
            Number<SignInArea>(nameof(SignInArea.RememberMeDays), area => area.RememberMeDays), Number<SignInArea>(nameof(SignInArea.MaxLoginAttempts), area => area.MaxLoginAttempts),
            Number<SignInArea>(nameof(SignInArea.LockoutMs), area => -(long)area.LockoutMs,
                Tighten<SignInArea>(nameof(SignInArea.LockoutMs), (before, next) => next.LockoutMs >= 0 && next.LockoutMs < Math.Min(before.LockoutMs, ShortestLockoutMs))),
            Off<SignInArea>(nameof(SignInArea.MatchUserAgent), area => area.MatchUserAgent), Off<SignInArea>(nameof(SignInArea.MatchUserIp), area => area.MatchUserIp),
            // Automatic is on or off by the cookie domain, so only from on to something else, or to off, can be less.
            Weaker<SignInArea>(nameof(SignInArea.OrganizrCookieForwardAuthOnly), (before, next) => before.OrganizrCookieForwardAuthOnly != false && next.OrganizrCookieForwardAuthOnly != true),
            Off<SignInArea>(nameof(SignInArea.OrganizrCookieHostOnly), area => area.OrganizrCookieHostOnly), Off<SignInArea>(nameof(SignInArea.RetireLegacySessionCookie), area => area.RetireLegacySessionCookie),
            // Only an address people go on to (ReturnUrls): nothing about the sign-in goes along.
            Weaker<SignInArea>(nameof(SignInArea.ReturnHosts), (before, next) => (next.ReturnHosts ?? []).Except(before.ReturnHosts ?? [], StringComparer.OrdinalIgnoreCase).Any()),
        ],
        [typeof(DirectoryArea)] =
        [
            .. Free(nameof(DirectoryArea.Enabled), nameof(DirectoryArea.Mode), nameof(DirectoryArea.Hosts), nameof(DirectoryArea.UserPrefix), nameof(DirectoryArea.UserSuffix),
                nameof(DirectoryArea.BindUsername), nameof(DirectoryArea.BaseDn), nameof(DirectoryArea.DirectoryType)),
            // Together with the servers: SigninSettingsAdmin.LessProtected.
            new(nameof(DirectoryArea.UseSsl), TokenMay.Tighten), new(nameof(DirectoryArea.UseStartTls), TokenMay.Tighten), new(nameof(DirectoryArea.VerifyCertificate), TokenMay.Tighten),
        ],
        [typeof(DirectoryGroupsArea)] =
        [
            .. Groups(nameof(DirectoryGroupsArea.Enabled), nameof(DirectoryGroupsArea.NestedGroups), nameof(DirectoryGroupsArea.DenyWhenNoMatch), nameof(DirectoryGroupsArea.DefaultGroupId)),
            // The order changes nothing (DirectoryGroupMapper.Decide): of all that match, the one with the most rights wins.
            Group(nameof(DirectoryGroupsArea.Mappings)) with { Compared = area => ((DirectoryGroupsArea)area).Mappings?.OrderBy(mapping => mapping.Key, StringComparer.Ordinal) },
        ],
        [typeof(SingleSignOnArea)] =
        [
            On<SingleSignOnArea>(nameof(SingleSignOnArea.Enabled), area => area.Enabled), On<SingleSignOnArea>(nameof(SingleSignOnArea.AutoCreateUsers), area => area.AutoCreateUsers),
            On<SingleSignOnArea>(nameof(SingleSignOnArea.LinkExistingUsers), area => area.LinkExistingUsers),
            .. Free(nameof(SingleSignOnArea.AutoRedirect), nameof(SingleSignOnArea.AutoRedirectProvider)),
            .. Groups(nameof(SingleSignOnArea.GroupClaim), nameof(SingleSignOnArea.UpdateGroupsOnLogin), nameof(SingleSignOnArea.DefaultGroupId), nameof(SingleSignOnArea.GroupMappingMode)),
            Group(nameof(SingleSignOnArea.GroupMappings)) with { Compared = area => InAnyOrder(((SingleSignOnArea)area).GroupMappings) },
        ],
        [typeof(SingleSignOnProviderArea)] =
        [
            .. Harmless(nameof(SingleSignOnProviderArea.Name), nameof(SingleSignOnProviderArea.ClientSecretExpires)),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.Enabled), area => area.Enabled),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.TrustUsernames), area => area.TrustUsernames),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.LinkAdmins), area => area.LinkAdmins),
            .. Free(nameof(SingleSignOnProviderArea.TenantId), nameof(SingleSignOnProviderArea.ClientId),
                nameof(SingleSignOnProviderArea.DiscoveryUrl), nameof(SingleSignOnProviderArea.Scopes),
                nameof(SingleSignOnProviderArea.IdTokenOnly)),
            .. Groups(nameof(SingleSignOnProviderArea.GroupClaim), nameof(SingleSignOnProviderArea.UpdateGroupsOnLogin)),
            Group(nameof(SingleSignOnProviderArea.GroupMappings)) with { Compared = area => InAnyOrder(((SingleSignOnProviderArea)area).GroupMappings) },
            // Signed out there, people would stay signed in here, or the other way round.
            Off<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.SignOutAtProvider), area => area.SignOutAtProvider),
            Off<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.BackChannelLogout), area => area.BackChannelLogout),
            Off<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.FrontChannelLogout), area => area.FrontChannelLogout),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.ClientAuth), (_, next) => next.ClientAuth == OidcProviderSettings.AuthNone),
            new(nameof(SingleSignOnProviderArea.ClientSecretFile), TokenMay.Nothing),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.PinnedKeys), (before, next) => !OnlyFewer(Pins(before), Pins(next))),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.TwoFactor), (before, next) => Strength(next.TwoFactor) is >= 0 and var strength && strength < Strength(before.TwoFactor)),
            new(nameof(SingleSignOnProviderArea.TrustProviderTwoFactor), TokenMay.Nothing),
            new(nameof(SingleSignOnProviderArea.TwoFactorAcr), TokenMay.Nothing),
            // Any number of hours, but not never.
            Number<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.RecheckHours), area => area.RecheckHours == 0 ? OidcProviderSettings.MaxRecheckHours + 1 : area.RecheckHours,
                Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.RecheckHours), (_, next) => next.RecheckHours == 0)),
        ],
        [typeof(RecoveryArea)] =
        [
            // As the save asks (SelfServiceAdmin.OpensUp), for each of them.
            On<RecoveryArea>(nameof(RecoveryArea.RecoveryEnabled), area => area.RecoveryEnabled, Tighten<RecoveryArea>(nameof(RecoveryArea.RecoveryEnabled), ForAdminsToo)),
            Tighten<RecoveryArea>(nameof(RecoveryArea.RecoveryForAdmins), ForAdminsToo),
            .. Harmless(nameof(RecoveryArea.RecoveryText), nameof(RecoveryArea.PasswordPortalName), nameof(RecoveryArea.PasswordExpiryNoticeDays)),
            Weaker<RecoveryArea>(nameof(RecoveryArea.Registration), (before, next) => Openness(next.Registration) > Openness(before.Registration)),
            Weaker<RecoveryArea>(nameof(RecoveryArea.RegistrationGroupId), (before, next) => GivesMore(before.NewAccountsJoin, next.NewAccountsJoin)), Off<RecoveryArea>(nameof(RecoveryArea.RegistrationVerifyEmail), area => area.RegistrationVerifyEmail),
            .. new[] { nameof(RecoveryArea.PasswordPortalUrl), nameof(RecoveryArea.PasswordPortalForgot), nameof(RecoveryArea.PasswordPortalChange), nameof(RecoveryArea.PasswordPortalRegister) }
                .Select(name => Weaker<RecoveryArea>(name, (_, next) => !string.IsNullOrWhiteSpace(next.PasswordPortalUrl))),
        ],
    };

    /// <summary>The fields of an area that a change can name.</summary>
    public static IEnumerable<PropertyInfo> Of(Type area) =>
        area.GetProperties().Where(field => !field.IsDefined(typeof(ReadOnlyAttribute), inherit: false) && !field.IsDefined(typeof(JsonIgnoreAttribute), inherit: false));

    /// <summary>Why a token can't make <paramref name="before"/> into <paramref name="next"/>, or null.</summary>
    public static AdminError? Refusal<T>(T before, T next)
        where T : class
    {
        foreach (var field in Of(typeof(T)))
        {
            if (JsonSerializer.Serialize(field.GetValue(before)) == JsonSerializer.Serialize(field.GetValue(next)))
            {
                continue;
            }

            var name = JsonNamingPolicy.CamelCase.ConvertName(field.Name);
            var rule = Areas.TryGetValue(typeof(T), out var fields) ? fields.FirstOrDefault(f => f.Name == field.Name) : null;
            if (rule is null or { May: TokenMay.Nothing })
            {
                return SignInChanges.PersonOnly($"Only a person changes {name}, on HomePort's admin pages.");
            }

            if (rule.Loosens?.Invoke(before, next) == true)
            {
                return SignInChanges.PersonOnly($"Only a person makes {name} less strict, on HomePort's admin pages.");
            }
        }

        return null;
    }

    /// <summary>
    /// The field <paramref name="name"/> (the API's) of <paramref name="area"/> after a token's change, and whether that made it weaker.
    /// </summary>
    /// <param name="asked">The save asked for it to be confirmed as a loosening (<see cref="AdminCall.AsksAsLoosening"/>).</param>
    public static WeakerField After<T>(string area, string name, T before, T next, bool asked)
        where T : class
    {
        var named = $"{area} {name}";
        var property = Of(typeof(T)).FirstOrDefault(field => JsonNamingPolicy.CamelCase.ConvertName(field.Name) == name);
        var rule = property is null || !Areas.TryGetValue(typeof(T), out var fields) ? null : fields.FirstOrDefault(field => field.Name == property.Name);
        if (rule is { Harmless: true })
        {
            return new(named);
        }

        // A secret, or a field nobody decided about: whether another one is weaker can't be told, so it may be. It has no value to compare.
        if (rule is null)
        {
            return new(named, true, Now: WeakerField.Mark(named), Was: WeakerField.Mark(named));
        }

        string Saved(T value) => JsonSerializer.Serialize(rule.Compared is { } compared ? compared(value) : property!.GetValue(value));
        var (was, now) = (Saved(before), Saved(next));
        if (was == now)
        {
            return new(named);
        }

        var weaker = rule.Weakens?.Invoke(before, next) ?? (asked && rule.May == TokenMay.Change);
        // A number that got stricter too: what alerted last is what the next one is compared with.
        return rule.Level is { } level ? new(named, weaker, level(next))
            : weaker || PartOf(named) is not null ? new(named, weaker, Now: WeakerField.Mark(now), Was: WeakerField.Mark(was))
            : new(named);
    }

    /// <summary>
    /// The one of <see cref="Parts"/> that <paramref name="named"/> (the area and the field) belongs to when it helps decide who signs
    /// in there, or as whom; otherwise null.
    /// </summary>
    public static string? PartOf(string named)
    {
        if (named.Split(' ') is not [var area, var field])
        {
            return null;
        }

        var (part, type) = area switch
        {
            "directory" => (Directory, typeof(DirectoryArea)),
            "directory-groups" => (Directory, typeof(DirectoryGroupsArea)),
            "single-sign-on" => (SingleSignOn, typeof(SingleSignOnArea)),
            _ when area.StartsWith("single-sign-on/", StringComparison.Ordinal) => (SingleSignOn, typeof(SingleSignOnProviderArea)),
            _ => (null, null),
        };
        return type is not null && Areas[type].FirstOrDefault(f => JsonNamingPolicy.CamelCase.ConvertName(f.Name) == field) is { Harmless: false } rule && !DecideNothing.Contains(rule.Name) ? part : null;
    }

    /// <summary>
    /// The kind of setting <paramref name="named"/> (the area and the field) is, in words. However many changes a token made before, the first
    /// of each kind that makes something weaker still alerts at once (<see cref="SecurityAlerts.SecurityAlertThrottle"/>), so what's worth
    /// that has a kind of its own. All providers share theirs.
    /// </summary>
    public static string KindOf(string named)
    {
        var at = named.LastIndexOf(' ');
        return (named[..Math.Max(at, 0)].Split('/')[0], named[(at + 1)..]) switch
        {
            (_, "bindPassword" or "clientSecret") => "a password or client secret",
            ("directory", _) => "the directory",
            ("directory-groups", _) => "the directory's groups",
            ("single-sign-on", "groupMappings" or "defaultGroupId" or "groupMappingMode" or "groupClaim" or "updateGroupsOnLogin") => "groups from single sign-on",
            ("single-sign-on", "enabled" or "autoCreateUsers" or "linkExistingUsers" or "trustUsernames" or "linkAdmins") => "who single sign-on lets in",
            ("single-sign-on", "twoFactor" or "trustProviderTwoFactor" or "twoFactorAcr") => "the second step",
            ("single-sign-on", "signOutAtProvider" or "backChannelLogout" or "frontChannelLogout" or "recheckHours") => "signing out",
            ("single-sign-on", _) => "single sign-on providers",
            ("sign-in", "maxLoginAttempts" or "lockoutMs") => "guessing passwords",
            ("sign-in", "resetUrl" or "forgotUsernameUrl" or "registerUrl" or "returnHosts") => "where the sign-in page leads",
            ("recovery", "registration" or "registrationGroupId" or "registrationVerifyEmail") => "registration",
            ("recovery", _) => "account recovery",
            _ => "other sign-in settings",
        };
    }

    /// <summary>Whether <paramref name="field"/> (the API's name) is known to be harmless wherever there's one called that.</summary>
    public static bool IsHarmless(string field)
    {
        var named = Areas.Values.SelectMany(fields => fields).Where(f => JsonNamingPolicy.CamelCase.ConvertName(f.Name) == field).ToList();
        return named.Count > 0 && named.TrueForAll(f => f.Harmless);
    }

    private static IEnumerable<TokenField> Harmless(params string[] names) => names.Select(name => new TokenField(name, TokenMay.Change, Harmless: true));

    private static IEnumerable<TokenField> Free(params string[] names) => names.Select(name => new TokenField(name, TokenMay.Change));

    private static TokenField Weaker<T>(string name, Func<T, T, bool> weakens, TokenField? field = null) =>
        (field ?? new TokenField(name, TokenMay.Change)) with { Weakens = (before, next) => weakens((T)before, (T)next) };

    private static TokenField On<T>(string name, Func<T, bool> on, TokenField? field = null) => Weaker<T>(name, (before, next) => on(next) && !on(before), field);

    private static TokenField Off<T>(string name, Func<T, bool> on) => Weaker<T>(name, (before, next) => on(before) && !on(next));

    private static TokenField Number<T>(string name, Func<T, long> level, TokenField? field = null) =>
        Weaker<T>(name, (before, next) => level(next) > level(before), field) with { Level = area => level((T)area) };

    private static TokenField Link(string name, Func<SignInArea, string?> address) =>
        Weaker<SignInArea>(name, (before, next) => !string.IsNullOrWhiteSpace(address(next)) && address(next) != address(before));

    /// <summary>
    /// One that helps decide which group people get. Every real change may give somebody more rights: that depends on the groups they're in
    /// and on what their account had, so it isn't worked out.
    /// </summary>
    private static TokenField Group(string name) => new(name, TokenMay.Change) { Weakens = (_, _) => true };

    private static IEnumerable<TokenField> Groups(params string[] names) => names.Select(Group);

    // A group with a lower number has more rights. Null is one nobody knows here: getting a group instead may be more.
    private static bool GivesMore(int? before, int? next) => next is { } now && (before is not { } was || now < was);

    /// <summary>
    /// The mappings as single sign-on looks them up, whatever order they're in: the order only counts between two spellings of one
    /// name, and <see cref="GroupMapper.Table"/> has settled that.
    /// </summary>
    private static List<KeyValuePair<string, int>>? InAnyOrder(Dictionary<string, int>? mappings) =>
        mappings is null ? null : [.. GroupMapper.Table(mappings).OrderBy(mapping => mapping.Key, StringComparer.Ordinal)];

    private static int Openness(string? registration) => registration switch
    {
        SelfService.SelfServiceSettings.RegistrationOpen => 2,
        SelfService.SelfServiceSettings.RegistrationPassword => 1,
        _ => 0,
    };

    private static TokenField Tighten<T>(string name, Func<T, T, bool> loosens) => new(name, TokenMay.Tighten, (before, next) => loosens((T)before, (T)next));

    // As sign-in reads it (OidcAssurance.Requires): what it doesn't know asks nothing. The save refuses a new value like that.
    private static int Strength(string? rule) => rule switch
    {
        OidcProviderSettings.TwoFactorEveryone => 2,
        OidcProviderSettings.TwoFactorAdmins => 1,
        OidcProviderSettings.TwoFactorNone => 0,
        _ => -1,
    };

    private static HashSet<string> Pins(SingleSignOnProviderArea provider) => [.. OidcKeyPins.Normalize((provider.PinnedKeys ?? []).Select(key => key ?? string.Empty))];

    private static bool OnlyFewer(HashSet<string> before, HashSet<string> next) => next.SetEquals(before) || (next.Count > 0 && next.IsSubsetOf(before));

    // Two switches, and both have to be on.
    private static bool ForAdminsToo(RecoveryArea before, RecoveryArea next) =>
        (next.RecoveryForAdmins && !before.RecoveryForAdmins) || (next is { RecoveryEnabled: true, RecoveryForAdmins: true } && !before.RecoveryEnabled);
}
