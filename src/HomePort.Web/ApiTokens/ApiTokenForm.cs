using HomePort.Web.AdminApi;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// The scopes and "Works for" of the token form on Admin > API tokens. admin:high tokens end after a day, so while it's
/// ticked the field shows one day and can't be changed; what was there before is kept, so unticking it gives it back.
/// </summary>
internal sealed class ApiTokenForm(int days, IEnumerable<string> scopes)
{
    /// <summary>What the person chose in "Works for", whatever admin:high says.</summary>
    public int ChosenDays { get; set; } = days;

    public HashSet<string> Scopes { get; } = [.. scopes];

    public bool High => Scopes.Contains(AgentScopes.AdminHigh);

    /// <summary>What "Works for" shows, and what the token gets.</summary>
    public int Days => High ? 1 : ChosenDays;

    public void Toggle(string scope, bool on)
    {
        if (!on)
        {
            Scopes.Remove(scope);
            return;
        }

        // logbook:write goes alone, and lasts a year.
        if (scope == AgentScopes.LogbookWrite)
        {
            Scopes.Clear();
            ChosenDays = ApiTokenRules.MaxDays;
        }
        else
        {
            Scopes.Remove(AgentScopes.LogbookWrite);
        }

        Scopes.Add(scope);
    }
}
