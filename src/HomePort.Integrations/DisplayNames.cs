namespace HomePort.Integrations;

/// <summary>Other people's names as the request widgets show them: never anything that looks like an email address.</summary>
public static class DisplayNames
{
    /// <summary>
    /// The first of <paramref name="names"/> that isn't empty, has no <c>@</c> and isn't <paramref name="email"/>, else
    /// <paramref name="fallback"/>. Apps fall back to the email for accounts without a name, and some let people pick an
    /// email as their name. Only for showing: accounts are matched by their real names.
    /// </summary>
    public static string Safe(string fallback, string? email, params IEnumerable<string?> names) =>
        names.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name) && !name.Contains('@', StringComparison.Ordinal) &&
                                     !string.Equals(name, email, StringComparison.OrdinalIgnoreCase))
        ?? fallback;
}
