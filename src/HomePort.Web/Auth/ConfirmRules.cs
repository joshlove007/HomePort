namespace HomePort.Web.Auth;

/// <summary>What the box asks somebody for.</summary>
internal enum ConfirmsWith
{
    /// <summary>The code from their authenticator app.</summary>
    Code,

    /// <summary>A fresh sign-in, with a second step, at a provider whose second step counts.</summary>
    Provider,

    /// <summary>That, or their password: it's their only second step, and it doesn't say clearly that there was one.</summary>
    ProviderOrPassword,

    /// <summary>Nothing right now: what they have can't be used, or HomePort can't tell.</summary>
    NotNow,

    /// <summary>Their password, or a fresh sign-in at any provider that was linked already.</summary>
    Password,
}

/// <param name="Code">They have HomePort's own two-factor sign-in.</param>
/// <param name="Asked">A second step is asked of them: an Admin or Co-Admin, and it isn't switched off.</param>
/// <param name="Counting">How many linked providers' second steps count and can be used now.</param>
/// <param name="Unclear">One of those didn't say clearly that a second step was used.</param>
/// <param name="NotNow">One can't be used right now, or HomePort can't tell (<see cref="SecondStep.NotNow"/>).</param>
internal sealed record ConfirmFacts(bool Code, bool Asked, int Counting, bool Unclear, bool NotNow);

/// <summary>One row of <see cref="ConfirmRules.Table"/>. What's null doesn't matter in it.</summary>
internal sealed record ConfirmRule(ConfirmsWith Answer, string Because)
{
    public bool? Code { get; init; }

    public bool? Asked { get; init; }

    /// <summary>At least this many.</summary>
    public int Counting { get; init; }

    public bool? Unclear { get; init; }

    public bool? NotNow { get; init; }

    public bool Matches(ConfirmFacts facts) =>
        (Code ?? facts.Code) == facts.Code && (Asked ?? facts.Asked) == facts.Asked && facts.Counting >= Counting &&
        (Unclear ?? facts.Unclear) == facts.Unclear && (NotNow ?? facts.NotNow) == facts.NotNow;
}

/// <summary>
/// What confirms it's them, over all their providers together (<see cref="SecondStepRules"/> decides about each one). The only
/// place that says when a password may do.
/// </summary>
internal static class ConfirmRules
{
    /// <summary>From the top: the first row that matches decides. The last one matches everything.</summary>
    public static IReadOnlyList<ConfirmRule> Table { get; } =
    [
        new(ConfirmsWith.Code, "HomePort's own code always works") { Code = true },
        new(ConfirmsWith.Password, "nobody asks a second step of them") { Asked = false },
        new(ConfirmsWith.Provider, "there's another one, which may say it clearly") { Counting = 2 },
        new(ConfirmsWith.Provider, "the one that can't be used now may say it clearly") { Counting = 1, NotNow = true },
        new(ConfirmsWith.ProviderOrPassword, "it's the only second step they have, and it isn't clear about it") { Counting = 1, Unclear = true },
        new(ConfirmsWith.Provider, "their provider can show it") { Counting = 1 },
        new(ConfirmsWith.NotNow, "one that can't be used now is still theirs") { NotNow = true },
        new(ConfirmsWith.Password, "they have no second step"),
    ];

    public static ConfirmsWith Answer(ConfirmFacts facts) => Table.First(rule => rule.Matches(facts)).Answer;
}
