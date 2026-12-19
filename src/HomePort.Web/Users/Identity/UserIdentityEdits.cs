using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.Users.Identity;

/// <summary>
/// Changes to an account's display name, principal name and other email addresses from HomePort itself (the users
/// page, the account page). Fields a directory or single sign-on provider manages are refused, whoever asks; the caller
/// checks who may edit the account (<see cref="UserRules.CheckCanManage"/>). Each method leaves the account unchanged
/// on refusal and names the field in <paramref name="changed"/> when it changed it.
/// </summary>
internal static class UserIdentityEdits
{
    public static async Task<AdminError?> SetDisplayNameAsync(HomePortDb db, User user, string? value, List<string> changed, CancellationToken cancellationToken)
    {
        var clean = IdentityValues.CleanDisplayName(value);
        if (clean == user.DisplayName)
        {
            return null;
        }

        if (value?.Trim().Length > IdentityValues.DisplayNameLimit)
        {
            return AdminError.OverLimit(IdentityValues.DisplayNameLimit);
        }

        if (await UserIdentity.CheckEditableAsync(db, user.Id, IdentityField.DisplayName, cancellationToken) is { } readOnly)
        {
            return readOnly;
        }

        user.DisplayName = clean;
        changed.Add("display name");
        return null;
    }

    public static async Task<AdminError?> SetPrincipalNameAsync(HomePortDb db, User user, string? value, List<string> changed, CancellationToken cancellationToken)
    {
        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(trimmed, user.PrincipalName, StringComparison.Ordinal))
        {
            return null;
        }

        if (await UserIdentity.CheckEditableAsync(db, user.Id, IdentityField.PrincipalName, cancellationToken) is { } readOnly)
        {
            return readOnly;
        }

        if (trimmed is not null)
        {
            if (trimmed.Length > IdentityValues.PrincipalNameLimit)
            {
                return AdminError.OverLimit(IdentityValues.PrincipalNameLimit);
            }

            if (trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || User.IsReservedEmail(trimmed))
            {
                return new AdminError(StatusCodes.Status409Conflict, "A principal name can't contain spaces or control characters");
            }

            if (await UserIdentity.TakenByAsync(db, trimmed, user.Id, cancellationToken) is not null)
            {
                return new AdminError(StatusCodes.Status409Conflict, $"Principal name: {trimmed} is already taken");
            }
        }

        user.PrincipalName = trimmed;
        changed.Add("principal name");
        return null;
    }

    public static async Task<AdminError?> SetOtherEmailsAsync(HomePortDb db, User user, IEnumerable<string> addresses, List<string> changed, CancellationToken cancellationToken)
    {
        var clean = new List<string>();
        foreach (var address in addresses.Select(a => a.Trim()).Where(a => a.Length > 0))
        {
            if (IdentityValues.CleanEmail(address) is not { } valid)
            {
                return new AdminError(StatusCodes.Status409Conflict, $"Email: {address} is not a valid email");
            }

            var lower = valid.ToLowerInvariant();
            if (!clean.Contains(lower, StringComparer.Ordinal) && !string.Equals(lower, user.Email, StringComparison.OrdinalIgnoreCase))
            {
                clean.Add(lower);
            }
        }

        if (clean.Count > IdentityValues.MaxOtherEmails)
        {
            return new AdminError(StatusCodes.Status409Conflict, $"At most {IdentityValues.MaxOtherEmails} other email addresses");
        }

        var joined = IdentitySync.Join(clean);
        if (!IdentitySync.Fits(joined))
        {
            return new AdminError(StatusCodes.Status409Conflict, $"The other email addresses are {joined!.Length} characters together; HomePort keeps at most {User.OtherEmailsLimit}. Remove some.");
        }

        if (joined == user.OtherEmails)
        {
            return null;
        }

        if (await UserIdentity.CheckEditableAsync(db, user.Id, IdentityField.OtherEmails, cancellationToken) is { } readOnly)
        {
            return readOnly;
        }

        foreach (var address in clean)
        {
            if (await UserIdentity.TakenByAsync(db, address, user.Id, cancellationToken) is not null)
            {
                return new AdminError(StatusCodes.Status409Conflict, $"Email: {address} is already taken");
            }
        }

        user.OtherEmails = joined;
        changed.Add("other emails");
        return null;
    }
}
