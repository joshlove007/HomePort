using HomePort.Data;

namespace HomePort.Web.Components.Admin;

/// <summary>What the users table's "More actions" menu can do for one person.</summary>
internal enum UserAction
{
    ResetPassword,
    Unlock,
    Unblock,
    Sessions,
    SignOutEverywhere,
    ResetTwoFactor,
    LinkDirectory,
    MakeLocal,
    RemoveSsoLinks,
    Delete,
}

/// <summary>The question asked before an action that ends sessions, weakens sign-in or can't be undone.</summary>
internal sealed record UserConfirmation(string Title, string Message, string Yes)
{
    /// <summary>What happens then, one by one, under the message.</summary>
    public IReadOnlyList<string> Points { get; init; } = [];

    /// <summary>What to do afterwards, under the points.</summary>
    public string? Afterwards { get; init; }
}

internal sealed record UserMenuItem(UserAction Action, string Label, string Icon, UserConfirmation? Confirm = null)
{
    /// <summary>Shown after a divider, at the bottom of the menu.</summary>
    public bool Destructive => Action == UserAction.Delete;
}

/// <summary>What the menu needs to know about the person and the caller. Every action checks again on the server.</summary>
internal sealed record UserMenuFacts(
    string Username,
    bool IsSelf,
    bool CanManage,
    bool CanSignOut,
    bool CallerIsAdmin,
    bool HasPassword,
    bool HasTwoFactor,
    bool CanLinkDirectory,
    bool HasSsoLinks,
    bool CanMakeLocal = false,
    bool FollowsShip = false,
    bool IsAdmin = false,
    bool Locked = false,
    bool Blocked = false,
    int TokensEnablingRevokes = 0);

/// <summary>What locking, disabling and enabling an account does to its sessions and API tokens, said before it's done.</summary>
internal static class AccountEffects
{
    public static string Lock(int tokens) => "Signs them out everywhere." + tokens switch
    {
        0 => string.Empty,
        1 => " Their API token is paused until they're unlocked.",
        _ => FormattableString.Invariant($" Their {tokens} API tokens are paused until they're unlocked."),
    };

    public static string Disable(int tokens) => tokens switch
    {
        0 => "Signs them out everywhere.",
        1 => "Signs them out everywhere and revokes their API token for good, even if you enable them again.",
        _ => FormattableString.Invariant($"Signs them out everywhere and revokes their {tokens} API tokens for good, even if you enable them again."),
    };

    /// <summary>For tokens that are still there on a disabled account; null when there are none.</summary>
    public static string? Enable(int tokens) => tokens switch
    {
        0 => null,
        1 => "Enabling them revokes their API token for good.",
        _ => FormattableString.Invariant($"Enabling them revokes their {tokens} API tokens for good."),
    };
}

/// <summary>
/// The users table's per-person menu: labelled items instead of a row of icons, and a confirmation for everything that
/// ends sessions, weakens how someone signs in or can't be undone. <see cref="RunAsync"/> is the only way the page runs
/// an item, so no such action skips its question.
/// </summary>
internal static class UserMenu
{
    public static string ResetTwoFactorQuestion(string name) => $"Turn off {name}'s two-factor sign-in? They sign in with their password alone until they set it up again.";

    public static string LinkDirectoryQuestion(string name) =>
        $"Let the directory account named '{name}' sign in to this account? Only do this when it's the same person: for an Admin or Co-Admin this is what lets their directory password in.";

    public static string MakeLocalQuestion(string name) =>
        $"Remove {name}'s directory link and stop directory sign-in for this account? They keep their HomePort password and any single sign-on links. That password may be a copy of their directory password (from a directory sign-in, or imported from Organizr), so set a new one if the directory password shouldn't work here.";

    public static string RemoveSsoLinksQuestion(string name, bool followsShip) => followsShip
        ? $"Remove {name}'s single sign-on links? Sessions they started that way end. While HomePort takes its people from SHIP, the SHIP link comes back at their next sign-in if HomePort knows whose account this is another way. If it doesn't, they can't sign in until an admin links them again."
        : $"Remove {name}'s single sign-on links? Signing in with those providers stops working for them, sessions they started that way end, and it isn't linked again automatically by their name or email: they or an admin have to link it explicitly.";

    // Changing their own password or turning off their own two-factor sign-in is on the account page, which asks for the
    // current password or a code.
    public static IReadOnlyList<UserMenuItem> For(UserMenuFacts user)
    {
        var name = user.Username;
        var items = new List<UserMenuItem>();
        if (user.CanManage && user.HasPassword && !user.IsSelf)
        {
            // Opens the password dialog, which is its own confirmation.
            items.Add(new(UserAction.ResetPassword, "Reset password…", MudBlazor.Icons.Material.Outlined.Password));
        }

        // HomePort's own lock and block. While it follows SHIP, SHIP has others of its own, so these say whose they are.
        var here = user.FollowsShip ? " in HomePort" : string.Empty;
        if (user.CanManage && user.Locked && !user.IsSelf)
        {
            items.Add(new(UserAction.Unlock, $"Unlock{here}…", MudBlazor.Icons.Material.Outlined.LockOpen,
                new($"Unlock{here}", $"Take away HomePort's lock on {name}'s account?", "Unlock")));
        }

        if (user.CanManage && user.Blocked && !user.IsSelf)
        {
            items.Add(new(UserAction.Unblock, $"Enable{here}…", MudBlazor.Icons.Material.Outlined.CheckCircle,
                new($"Enable{here}", $"Let {name}'s account work in HomePort again?", "Enable")
                {
                    Points = AccountEffects.Enable(user.TokensEnablingRevokes) is { } tokens ? [tokens] : [],
                }));
        }

        items.Add(new(UserAction.Sessions, "Sessions", MudBlazor.Icons.Material.Outlined.Devices));
        if (user.CanSignOut)
        {
            items.Add(new(UserAction.SignOutEverywhere, "Sign out everywhere…", MudBlazor.Icons.Material.Outlined.Logout,
                new("Sign out everywhere", user.IsSelf
                    ? "End all of your sessions, this one included?"
                    : $"End all of {name}'s sessions? They'll have to sign in again.", "Sign out")));
        }

        if (user.CallerIsAdmin && user.HasTwoFactor && !user.IsSelf)
        {
            items.Add(new(UserAction.ResetTwoFactor, "Reset two-factor sign-in…", MudBlazor.Icons.Material.Outlined.PhonelinkErase,
                // An Admin's or Co-Admin's opens a dialog that also confirms it's you.
                user.IsAdmin ? null : new("Reset two-factor sign-in", ResetTwoFactorQuestion(name), "Reset")));
        }

        if (user.CallerIsAdmin && user.CanLinkDirectory)
        {
            items.Add(new(UserAction.LinkDirectory, "Link to directory…", MudBlazor.Icons.Material.Outlined.AccountTree,
                user.IsAdmin ? null : new("Link to directory", LinkDirectoryQuestion(name), "Link")));
        }

        if (user.CallerIsAdmin && user.CanMakeLocal)
        {
            items.Add(new(UserAction.MakeLocal, "Make local (unlink directory)…", MudBlazor.Icons.Material.Outlined.LinkOff,
                user.IsAdmin ? null : new("Make this account local", MakeLocalQuestion(name), "Make local")));
        }

        if (user.CallerIsAdmin && user.HasSsoLinks && !user.IsSelf)
        {
            items.Add(new(UserAction.RemoveSsoLinks, "Remove single sign-on links…", MudBlazor.Icons.Material.Outlined.LinkOff,
                user.IsAdmin ? null : new("Remove single sign-on links", RemoveSsoLinksQuestion(name, user.FollowsShip), "Remove")));
        }

        if (user.CanManage && !user.IsSelf)
        {
            items.Add(new(UserAction.Delete, "Delete user…", MudBlazor.Icons.Material.Outlined.Delete,
                new("Delete user", $"Delete {name}? Their sessions end and this can't be undone.", "Delete")));
        }

        return items;
    }

    /// <summary>Asks <paramref name="confirm"/> first when the item needs it; runs it only when the answer is yes. True when it ran.</summary>
    public static async Task<bool> RunAsync(UserMenuItem item, Func<UserConfirmation, Task<bool>> confirm, Func<Task> run)
    {
        if (item.Confirm is { } question && !await confirm(question))
        {
            return false;
        }

        await run();
        return true;
    }
}

/// <summary>One way someone can sign in, as the users table shows it.</summary>
internal sealed record UserSignInMethod(string Label, string? ProviderId = null, string? Icon = null);

internal static class UserSignInMethods
{
    /// <summary>While HomePort follows SHIP: SHIP for whoever it lets in (<c>ShipTies</c>), and the Local account's password.</summary>
    public static IReadOnlyList<UserSignInMethod> Following(User user, bool canSignIn, string? shipProvider) =>
        user.IsLocalAccount ? [new("Password", Icon: MudBlazor.Icons.Material.Outlined.Password)]
        : canSignIn && shipProvider is not null ? [new(Auth.ShipDirectory.ShipMode.Label, shipProvider)]
        : [];

    /// <summary>
    /// A HomePort password (not while sign-in checks the directory only, <paramref name="directoryOnly"/>: it's refused
    /// then), the directory, then each single sign-on provider linked, by its button name. <paramref name="providerNames"/>
    /// maps provider ids to names; unknown ids show as "Single sign-on".
    /// </summary>
    public static IReadOnlyList<UserSignInMethod> For(User user, IEnumerable<string> linkedProviders, IReadOnlyDictionary<string, string> providerNames, bool directoryOnly = false)
    {
        var methods = new List<UserSignInMethod>();
        var providers = linkedProviders.Distinct(StringComparer.Ordinal).ToList();
        if (!string.IsNullOrEmpty(user.PasswordHash) && (!directoryOnly || user.DirectorySignInDisabled))
        {
            methods.Add(new("Password", Icon: MudBlazor.Icons.Material.Outlined.Password));
        }

        if (user.AuthSource == DirectoryIdentity.Provider || providers.Contains(DirectoryIdentity.Provider))
        {
            methods.Add(new("Directory", Icon: MudBlazor.Icons.Material.Outlined.AccountTree));
        }

        foreach (var provider in providers.Where(Auth.Oidc.ExternalLoginKinds.IsSso).Order(StringComparer.Ordinal))
        {
            methods.Add(new(providerNames.TryGetValue(provider, out var name) ? name : "Single sign-on", provider));
        }

        return methods;
    }
}
