using System.Text.Json;
using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What an OIDC sign-in does about a second step (<see cref="OidcAssurance.Decide"/>).</summary>
internal enum TwoFactorStep
{
    /// <summary>Sign in.</summary>
    Continue,

    /// <summary>Ask the provider once more, with <c>acr_values</c> and <c>prompt=login</c>.</summary>
    RetryAtProvider,

    /// <summary>Ask for the person's HomePort two-factor code before signing in.</summary>
    AskHomePortCode,

    /// <summary>Refuse the sign-in.</summary>
    Refuse,
}

/// <summary>
/// How sure a single sign-on is: the <c>amr</c> (RFC 8176) and <c>acr</c> the provider reports, whether they prove a
/// second step, and what a provider's "two-factor" setting makes of that. Pure, so tests drive it with tables.
/// </summary>
internal static class OidcAssurance
{
    /// <summary><see cref="Session.SecondFactor"/>: the provider proved a second step.</summary>
    public const string ByProvider = "provider";

    /// <summary><see cref="Session.SecondFactor"/>: HomePort checked its own code.</summary>
    public const string ByHomePort = "homeport";

    // RFC 8176 methods that are a second factor next to a password.
    private static readonly string[] SecondFactors = ["otp", "hwk", "swk", "fido", "sms"];

    /// <summary>The <c>amr</c> values: an array of strings, or (leniently) one string.</summary>
    public static IReadOnlyList<string> Amr(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object || !claims.TryGetProperty("amr", out var amr))
        {
            return [];
        }

        return amr.ValueKind switch
        {
            JsonValueKind.Array => [.. amr.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal)],
            JsonValueKind.String when amr.GetString() is { Length: > 0 } one => [one],
            _ => [],
        };
    }

    /// <summary>
    /// True when the provider says a second step was done: <c>amr</c> holds <c>mfa</c>, or a password plus one of
    /// <c>otp</c>, <c>hwk</c>, <c>swk</c>, <c>fido</c> or <c>sms</c>; or <c>acr</c> is exactly <paramref name="mfaAcr"/>.
    /// </summary>
    public static bool ProvesSecondFactor(IReadOnlyCollection<string> amr, string? acr, string? mfaAcr) =>
        SaysSecondFactor(amr, acr, mfaAcr) ||
        (amr.Contains("pwd", StringComparer.Ordinal) && amr.Any(method => SecondFactors.Contains(method, StringComparer.Ordinal)));

    /// <summary>
    /// The stricter one for confirming it's them (<see cref="SignInProof"/>), as the suite's standard has it: the provider says
    /// so itself, with <c>mfa</c> in <c>amr</c> or with <paramref name="mfaAcr"/>. A password next to another method isn't enough:
    /// a remembered device can be one.
    /// </summary>
    public static bool SaysSecondFactor(IReadOnlyCollection<string> amr, string? acr, string? mfaAcr) =>
        amr.Contains("mfa", StringComparer.Ordinal) ||
        (!string.IsNullOrWhiteSpace(mfaAcr) && acr is not null && string.Equals(acr, mfaAcr.Trim(), StringComparison.Ordinal));

    /// <summary>Whether <paramref name="rule"/> asks a second step of someone in group <paramref name="groupId"/>; "admins" means Admins and Co-Admins.</summary>
    public static bool Requires(string? rule, int groupId) => rule switch
    {
        OidcProviderSettings.TwoFactorEveryone => true,
        OidcProviderSettings.TwoFactorAdmins => GroupLevels.Allows(groupId, GroupLevels.CoAdmin),
        _ => false,
    };

    /// <summary>
    /// What to do with a sign-in by someone in group <paramref name="groupId"/> (the HomePort group they land in, after
    /// group mapping):
    /// <list type="bullet">
    /// <item>a second step the provider proved, while it's trusted: sign in;</item>
    /// <item>the provider isn't trusted and the person has a HomePort code: ask for it;</item>
    /// <item>nothing is required of them: sign in;</item>
    /// <item>required and not proved: ask the provider once more when it can be asked (<paramref name="canRetry"/>),
    /// else ask for the HomePort code, else refuse.</item>
    /// </list>
    /// </summary>
    public static TwoFactorStep Decide(OidcProviderSettings provider, int groupId, bool proved, bool retried, bool canRetry, bool hasHomePortCode, bool linkingAdmin = false)
    {
        if (provider.TrustProviderTwoFactor && proved)
        {
            return TwoFactorStep.Continue;
        }

        if ((!provider.TrustProviderTwoFactor || linkingAdmin) && hasHomePortCode)
        {
            return TwoFactorStep.AskHomePortCode;
        }

        if (!Requires(provider.TwoFactor, groupId))
        {
            return TwoFactorStep.Continue;
        }

        if (provider.TrustProviderTwoFactor && canRetry && !retried)
        {
            return TwoFactorStep.RetryAtProvider;
        }

        return hasHomePortCode ? TwoFactorStep.AskHomePortCode : TwoFactorStep.Refuse;
    }

    /// <summary>
    /// The <c>acr_values</c> to ask again with, or null when the provider can't be asked: no value configured, or the
    /// provider lists the values it supports and this isn't one.
    /// </summary>
    public static string? RetryAcr(OidcProviderSettings provider, OidcDiscovery discovery)
    {
        var acr = provider.TwoFactorAcr.Trim();
        return acr.Length == 0 || (discovery.AcrValuesSupported is { } supported && !supported.Contains(acr, StringComparer.Ordinal)) ? null : acr;
    }

    /// <summary>The refusal when SHIP was asked for a second step and said no. With <paramref name="canOpen"/>, a button to SHIP's security page is under it.</summary>
    public static string NoSecondStepInShip(string shipName, bool canOpen, bool linking = false) =>
        (linking
            ? $"{shipName} didn't confirm a second sign-in step (like an authenticator app), and it's needed to link your account. "
            : $"HomePort needs a second sign-in step (like an authenticator app) for your account, and {shipName} didn't confirm one. ") +
        (canOpen
            ? $"Set up an authenticator app in {shipName} (it opens in a new tab). Then come back here and {(linking ? "try" : "sign in")} again."
            : $"Sign in to {shipName} itself, set it up in your account there, then {(linking ? "try here" : "sign in here")} again.");

    /// <summary>The refusal shown when a second step is required and nothing could prove one.</summary>
    public static string RefusalMessage(OidcProviderSettings provider, string providerName, bool followsShip = false) =>
        // While HomePort follows SHIP there's no other way in to set anything up here first.
        followsShip
            ? $"HomePort needs a second sign-in step (like an authenticator app) for your account, and {providerName} didn't confirm one. Set it up in {providerName}, then sign in again."
        : provider.TrustProviderTwoFactor
            ? $"HomePort needs a second sign-in step (like an authenticator app) for your account, and {providerName} didn't confirm one. Turn on two-step verification at {providerName}, or set up two-factor sign-in in HomePort, then sign in again."
            : $"HomePort needs its own two-factor sign-in for your account after {providerName}, and you haven't set it up. Sign in another way and turn it on under Account › Security, or ask an admin.";
}
