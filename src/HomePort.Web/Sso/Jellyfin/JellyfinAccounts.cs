using HomePort.Data;
using HomePort.Integrations.Jellyfin;
using HomePort.Web.Auth;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Passwordless sign-in to Jellyfin for single sign-on users (docs/spec/auth-and-sso.md §7.2): find their Jellyfin
/// account by name, then approve a Quick Connect code for it with the API key.
/// <para>
/// Unlike Organizr, only names HomePort trusts pick the account, because whoever matches gets that Jellyfin account
/// without a password: the names the identity provider vouches for (<see cref="TrustedUsernameKey"/>,
/// <see cref="TrustedEmailKey"/>), and the HomePort username and email when <see cref="User.IdentifiersTrusted"/> says
/// a directory, an import or an Admin set them. Display names and names people gave themselves never count, and the
/// part before <c>@</c> is only tried for usernames (a UPN like <c>bob@example.com</c>), never for email addresses.
/// </para>
/// </summary>
internal static class JellyfinAccounts
{
    /// <summary><see cref="SignInEvent.ProviderTokens"/> keys the OIDC flow fills with the names its provider vouches for.</summary>
    public const string TrustedUsernameKey = "trustedUsername";
    public const string TrustedEmailKey = "trustedEmail";

    /// <summary>The names to look for, most specific first, without duplicates.</summary>
    public static IReadOnlyList<string> CandidateNames(SignInEvent signIn)
    {
        var usernames = new List<string?>();
        var emails = new List<string?>();
        usernames.Add(signIn.ProviderTokens.GetValueOrDefault(TrustedUsernameKey));
        emails.Add(signIn.ProviderTokens.GetValueOrDefault(TrustedEmailKey));
        if (signIn.User.IdentifiersTrusted)
        {
            usernames.Add(signIn.User.Username);
            emails.Add(signIn.User.Email);
        }

        var names = new List<string>();
        foreach (var name in usernames.OfType<string>().Select(n => n.Trim()).Where(n => n.Length > 0))
        {
            names.Add(name);
            if (name.IndexOf('@', StringComparison.Ordinal) is > 0 and var at)
            {
                names.Add(name[..at]);
            }
        }

        names.AddRange(emails.OfType<string>().Select(e => e.Trim()).Where(e => e.Length > 0));
        return [.. names.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The first enabled Jellyfin user whose name equals a candidate (ignoring case), in candidate order.</summary>
    public static JellyfinUser? Match(IReadOnlyList<string> candidates, IReadOnlyList<JellyfinUser> users)
    {
        foreach (var candidate in candidates)
        {
            var user = users.FirstOrDefault(u =>
                !string.IsNullOrEmpty(u.Id) && u.Policy?.IsDisabled != true && string.Equals(u.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (user is not null)
            {
                return user;
            }
        }

        return null;
    }

    /// <summary>
    /// The Jellyfin account for this sign-in, or null when nobody matches. <paramref name="admin"/> carries the API key.
    /// </summary>
    public static async Task<JellyfinUser?> FindUserAsync(JellyfinClient client, JellyfinCaller admin, SignInEvent signIn, CancellationToken cancellationToken)
    {
        var candidates = CandidateNames(signIn);
        return candidates.Count == 0 ? null : Match(candidates, await client.GetUsersAsync(admin, cancellationToken));
    }
}
