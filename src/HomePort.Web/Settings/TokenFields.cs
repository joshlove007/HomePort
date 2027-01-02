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

    /// <summary>It's weaker by either: <see cref="Weakens"/>, or the save asking.</summary>
    public bool OrAsked { get; init; }

    /// <summary>For a number that <see cref="Weakens"/> is about: how weak it is, higher is weaker.</summary>
    public Func<object, long>? Level { get; init; }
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
            .. Free(nameof(DirectoryGroupsArea.Enabled), nameof(DirectoryGroupsArea.NestedGroups), nameof(DirectoryGroupsArea.DenyWhenNoMatch)),
            Rights<DirectoryGroupsArea>(nameof(DirectoryGroupsArea.Mappings), (before, next) => MappingGivesMore(before.Mappings, before.EveryoneElse, next.Mappings, next.EveryoneElse, highest: true)),
            Rights<DirectoryGroupsArea>(nameof(DirectoryGroupsArea.DefaultGroupId), (before, next) => GivesMore(before.DefaultGroupId, next.DefaultGroupId)),
        ],
        [typeof(SingleSignOnArea)] =
        [
            On<SingleSignOnArea>(nameof(SingleSignOnArea.Enabled), area => area.Enabled), On<SingleSignOnArea>(nameof(SingleSignOnArea.AutoCreateUsers), area => area.AutoCreateUsers),
            On<SingleSignOnArea>(nameof(SingleSignOnArea.LinkExistingUsers), area => area.LinkExistingUsers),
            .. Free(nameof(SingleSignOnArea.AutoRedirect), nameof(SingleSignOnArea.AutoRedirectProvider), nameof(SingleSignOnArea.GroupClaim), nameof(SingleSignOnArea.UpdateGroupsOnLogin)),
            Rights<SingleSignOnArea>(nameof(SingleSignOnArea.GroupMappings), (before, next) => MappingGivesMore(before.GroupMappings, before.EveryoneElse, next.GroupMappings, next.EveryoneElse,
                next.GroupMappingMode == OidcSettings.ModeHighest)),
            Rights<SingleSignOnArea>(nameof(SingleSignOnArea.DefaultGroupId), (before, next) => GivesMore(before.EveryoneElse, next.EveryoneElse)),
            Rights<SingleSignOnArea>(nameof(SingleSignOnArea.GroupMappingMode), (before, next) => ModeRank(next.GroupMappingMode) > ModeRank(before.GroupMappingMode)),
        ],
        [typeof(SingleSignOnProviderArea)] =
        [
            .. Harmless(nameof(SingleSignOnProviderArea.Name), nameof(SingleSignOnProviderArea.ClientSecretExpires)),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.Enabled), area => area.Enabled),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.TrustUsernames), area => area.TrustUsernames),
            On<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.LinkAdmins), area => area.LinkAdmins),
            .. Free(nameof(SingleSignOnProviderArea.TenantId), nameof(SingleSignOnProviderArea.ClientId),
                nameof(SingleSignOnProviderArea.DiscoveryUrl), nameof(SingleSignOnProviderArea.Scopes),
                nameof(SingleSignOnProviderArea.GroupClaim), nameof(SingleSignOnProviderArea.UpdateGroupsOnLogin),
                nameof(SingleSignOnProviderArea.IdTokenOnly)),
            Rights<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.GroupMappings), (before, next) => MappingGivesMore(before.UsedMappings, before.EveryoneElse, next.UsedMappings, next.EveryoneElse, next.HighestCounts)),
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
        // A secret isn't one of these: nobody can say whether another one is weaker.
        if (rule is null or { Harmless: true })
        {
            return new(named);
        }

        var (was, now) = (JsonSerializer.Serialize(property!.GetValue(before)), JsonSerializer.Serialize(property.GetValue(next)));
        var weaker = was != now && ((rule.Weakens?.Invoke(before, next) ?? false) || (asked && rule.May == TokenMay.Change && (rule.Weakens is null || rule.OrAsked)));
        return weaker && rule.Level is { } level ? new(named, true, level(next))
            : was != now && (weaker || PartOf(named) is not null) ? new(named, weaker, Now: WeakerField.Mark(now), Was: WeakerField.Mark(was))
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

    private static TokenField Rights<T>(string name, Func<T, T, bool> givesMore) => Weaker<T>(name, givesMore) with { OrAsked = true };

    // A group with a lower number has more rights. Null is one nobody knows here: getting a group instead may be more.
    private static bool GivesMore(int? before, int? next) => next is { } now && (before is not { } was || now < was);

    /// <summary>
    /// Whether somebody in one of the mapped groups may get more rights: by its own mapping, by another they're in once that one
    /// is gone (unless the one with the most rights counted already, <paramref name="highest"/>), or as somebody no mapping matches.
    /// </summary>
    private static bool MappingGivesMore(Dictionary<string, int>? before, int? elseBefore, Dictionary<string, int>? next, int? elseNext, bool highest)
    {
        var (old, now) = (Trimmed(before), Trimmed(next));
        return old.Keys.Union(now.Keys, StringComparer.OrdinalIgnoreCase).Any(key =>
            GivesMore(old.TryGetValue(key, out var was) ? was : elseBefore, now.TryGetValue(key, out var mapped) ? mapped : elseNext) ||
            (!highest && old.TryGetValue(key, out var gone) && !now.ContainsKey(key) && now.Values.Any(other => other < gone)));

        static Dictionary<string, int> Trimmed(Dictionary<string, int>? mappings) =>
            (mappings ?? []).GroupBy(m => m.Key.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Min(m => m.Value), StringComparer.OrdinalIgnoreCase);
    }

    private static int ModeRank(string? mode) => mode switch
    {
        OidcSettings.ModeHighest => 2,
        OidcSettings.ModeFirst => 1,
        _ => 0,
    };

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
