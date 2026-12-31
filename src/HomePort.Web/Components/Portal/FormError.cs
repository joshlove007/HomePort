namespace HomePort.Web.Components.Portal;

/// <summary>
/// Why a posted form came back, and which field to fix. The pages are static, so the answer is a whole new page: the
/// field takes focus when it opens and is described by the message, so nobody has to go looking for either.
/// </summary>
/// <param name="Id">The id of the element showing <paramref name="Message"/>.</param>
/// <param name="Field">The id of the field to fix; null when it isn't about one (too many attempts, for example).</param>
internal sealed record FormError(string Id, string Message, string? Field = null)
{
    /// <summary>
    /// For the element showing the message, on a page where no field is marked first: when none is to blame, the message
    /// itself takes focus.
    /// </summary>
    public Dictionary<string, object> MessageAttributes() =>
        Field is null ? new() { ["tabindex"] = "-1", ["autofocus"] = true } : [];

    /// <summary>
    /// What a field gets from the form's error, if there is one. <paramref name="first"/> is the field that takes focus
    /// when none is to blame.
    /// </summary>
    public static Dictionary<string, object> Attributes(FormError? error, string field, string? hint = null, bool first = false)
    {
        var attributes = new Dictionary<string, object>();
        var wrong = error?.Field == field;
        var focus = wrong || (first && error?.Field is null);
        var described = error is null || !focus ? hint : hint is null ? error.Id : $"{error.Id} {hint}";
        if (described is not null)
        {
            attributes["aria-describedby"] = described;
        }

        if (wrong)
        {
            attributes["aria-invalid"] = "true";
        }

        if (focus)
        {
            attributes["autofocus"] = true;
        }

        return attributes;
    }
}
