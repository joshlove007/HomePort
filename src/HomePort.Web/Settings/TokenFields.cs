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
/// <param name="Harmless">Says nothing about who gets in, how, or where people are sent, so several changes may share one alert. Anything else alerts each time.</param>
internal sealed record TokenField(string Name, TokenMay May, Func<object, object, bool>? Loosens = null, bool Harmless = false);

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

    public static IReadOnlyDictionary<Type, IReadOnlyList<TokenField>> Areas { get; } = new Dictionary<Type, IReadOnlyList<TokenField>>
    {
        [typeof(SignInArea)] =
        [
            .. Harmless(nameof(SignInArea.Title), nameof(SignInArea.Text), nameof(SignInArea.ResetText), nameof(SignInArea.ForgotUsernameText), nameof(SignInArea.RegisterText),
                nameof(SignInArea.NewTab), nameof(SignInArea.RememberMeDefault)),
            .. Free(nameof(SignInArea.Layout), nameof(SignInArea.ResetUrl), nameof(SignInArea.ForgotUsernameUrl), nameof(SignInArea.RegisterUrl)),
            // Both numbers have a highest value, so neither switches anything off.
            .. Free(nameof(SignInArea.RememberMeDays), nameof(SignInArea.MaxLoginAttempts)),
            Tighten<SignInArea>(nameof(SignInArea.LockoutMs), (before, next) => next.LockoutMs >= 0 && next.LockoutMs < Math.Min(before.LockoutMs, ShortestLockoutMs)),
            .. Free(nameof(SignInArea.MatchUserAgent), nameof(SignInArea.MatchUserIp), nameof(SignInArea.OrganizrCookieForwardAuthOnly),
                nameof(SignInArea.OrganizrCookieHostOnly), nameof(SignInArea.RetireLegacySessionCookie)),
            // Only an address people go on to (ReturnUrls): nothing about the sign-in goes along.
            .. Free(nameof(SignInArea.ReturnHosts)),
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
            .. Free(nameof(DirectoryGroupsArea.Enabled), nameof(DirectoryGroupsArea.Mappings), nameof(DirectoryGroupsArea.NestedGroups),
                nameof(DirectoryGroupsArea.DefaultGroupId), nameof(DirectoryGroupsArea.DenyWhenNoMatch)),
        ],
        [typeof(SingleSignOnArea)] =
        [
            .. Free(nameof(SingleSignOnArea.Enabled), nameof(SingleSignOnArea.AutoRedirect), nameof(SingleSignOnArea.AutoRedirectProvider), nameof(SingleSignOnArea.AutoCreateUsers),
                nameof(SingleSignOnArea.LinkExistingUsers), nameof(SingleSignOnArea.DefaultGroupId), nameof(SingleSignOnArea.GroupClaim), nameof(SingleSignOnArea.GroupMappings),
                nameof(SingleSignOnArea.GroupMappingMode), nameof(SingleSignOnArea.UpdateGroupsOnLogin)),
        ],
        [typeof(SingleSignOnProviderArea)] =
        [
            .. Harmless(nameof(SingleSignOnProviderArea.Name), nameof(SingleSignOnProviderArea.ClientSecretExpires)),
            .. Free(nameof(SingleSignOnProviderArea.Enabled), nameof(SingleSignOnProviderArea.TenantId), nameof(SingleSignOnProviderArea.ClientId),
                nameof(SingleSignOnProviderArea.DiscoveryUrl), nameof(SingleSignOnProviderArea.Scopes),
                nameof(SingleSignOnProviderArea.GroupClaim), nameof(SingleSignOnProviderArea.GroupMappings), nameof(SingleSignOnProviderArea.UpdateGroupsOnLogin),
                nameof(SingleSignOnProviderArea.TrustUsernames), nameof(SingleSignOnProviderArea.LinkAdmins), nameof(SingleSignOnProviderArea.IdTokenOnly),
                nameof(SingleSignOnProviderArea.SignOutAtProvider), nameof(SingleSignOnProviderArea.BackChannelLogout), nameof(SingleSignOnProviderArea.FrontChannelLogout)),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.ClientAuth), (_, next) => next.ClientAuth == OidcProviderSettings.AuthNone),
            new(nameof(SingleSignOnProviderArea.ClientSecretFile), TokenMay.Nothing),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.PinnedKeys), (before, next) => !OnlyFewer(Pins(before), Pins(next))),
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.TwoFactor), (before, next) => Strength(next.TwoFactor) is >= 0 and var strength && strength < Strength(before.TwoFactor)),
            new(nameof(SingleSignOnProviderArea.TrustProviderTwoFactor), TokenMay.Nothing),
            new(nameof(SingleSignOnProviderArea.TwoFactorAcr), TokenMay.Nothing),
            // Any number of hours, but not never.
            Tighten<SingleSignOnProviderArea>(nameof(SingleSignOnProviderArea.RecheckHours), (_, next) => next.RecheckHours == 0),
        ],
        [typeof(RecoveryArea)] =
        [
            Tighten<RecoveryArea>(nameof(RecoveryArea.RecoveryEnabled), ForAdminsToo), Tighten<RecoveryArea>(nameof(RecoveryArea.RecoveryForAdmins), ForAdminsToo),
            .. Harmless(nameof(RecoveryArea.RecoveryText), nameof(RecoveryArea.PasswordPortalName), nameof(RecoveryArea.PasswordExpiryNoticeDays)),
            .. Free(nameof(RecoveryArea.Registration), nameof(RecoveryArea.RegistrationGroupId), nameof(RecoveryArea.RegistrationVerifyEmail),
                nameof(RecoveryArea.PasswordPortalUrl), nameof(RecoveryArea.PasswordPortalForgot), nameof(RecoveryArea.PasswordPortalChange),
                nameof(RecoveryArea.PasswordPortalRegister)),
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

    /// <summary>Whether <paramref name="field"/> (the API's name) is known to be harmless wherever there's one called that.</summary>
    public static bool IsHarmless(string field)
    {
        var named = Areas.Values.SelectMany(fields => fields).Where(f => JsonNamingPolicy.CamelCase.ConvertName(f.Name) == field).ToList();
        return named.Count > 0 && named.TrueForAll(f => f.Harmless);
    }

    private static IEnumerable<TokenField> Harmless(params string[] names) => names.Select(name => new TokenField(name, TokenMay.Change, Harmless: true));

    private static IEnumerable<TokenField> Free(params string[] names) => names.Select(name => new TokenField(name, TokenMay.Change));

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
