namespace HomePort.Web.Auth;

/// <summary>Whose a provider is, going by one thing HomePort looked at.</summary>
internal enum SaysWho
{
    /// <summary>It didn't say: no answer, or one that isn't a whole document for this address.</summary>
    Nothing,
    Theirs,
    Another,
}

/// <summary>Whether single sign-on, and its second step, count at all: both switches on.</summary>
internal enum SsoCounts
{
    Yes,
    SwitchedOffSince,
    NotAllAlong,
}

/// <param name="LinkedBefore">The link was made before the session began.</param>
/// <param name="Saved">The provider's settings were saved since the session began. What counted before that isn't known any more.</param>
/// <param name="Trusted">The provider's second step is trusted now.</param>
/// <param name="On">The provider is switched on now.</param>
/// <param name="Document">Its discovery document, read now or kept from before.</param>
/// <param name="Remembered">Who it was when it last said so, with the address, tenant and client it has now (<see cref="Oidc.KnownIssuers"/>).</param>
/// <param name="Fits">The link was made with the settings as they are, or the address is its issuer's own.</param>
/// <param name="Readable">The stored settings that say all this can be read.</param>
internal sealed record SecondStepFacts(
    bool LinkedBefore, SsoCounts Sso, bool Saved, bool Trusted, bool On, SaysWho Document, SaysWho Remembered, bool Fits, bool Readable);

/// <summary>One row of <see cref="SecondStepRules.Table"/>. What's null doesn't matter in it.</summary>
internal sealed record SecondStepRule(SecondStep Answer, string Because)
{
    public bool? LinkedBefore { get; init; }

    public SsoCounts? Sso { get; init; }

    public bool? Saved { get; init; }

    public bool? Trusted { get; init; }

    public bool? On { get; init; }

    public SaysWho? Document { get; init; }

    public SaysWho? Remembered { get; init; }

    public bool? Fits { get; init; }

    public bool? Readable { get; init; }

    public bool Matches(SecondStepFacts facts) =>
        Is(LinkedBefore, facts.LinkedBefore) && Is(Sso, facts.Sso) && Is(Saved, facts.Saved) && Is(Trusted, facts.Trusted) &&
        Is(On, facts.On) && Is(Document, facts.Document) && Is(Remembered, facts.Remembered) && Is(Fits, facts.Fits) && Is(Readable, facts.Readable);

    private static bool Is<T>(T? wanted, T value) where T : struct => wanted is not { } one || EqualityComparer<T>.Default.Equals(one, value);
}

/// <summary>
/// Whether somebody's link to a provider is a second step, decided in one place. Only <see cref="SecondStep.None"/> may lead to
/// the password alone, so each of those rows says what HomePort knows for certain.
/// </summary>
internal static class SecondStepRules
{
    /// <summary>From the top: the first row that matches decides. The last one matches everything.</summary>
    public static IReadOnlyList<SecondStepRule> Table { get; } =
    [
        new(SecondStep.None, "linked after the session began, so the account had none when it did") { LinkedBefore = false },
        new(SecondStep.None, "single sign-on's second step didn't count at any time since") { Sso = SsoCounts.NotAllAlong },
        new(SecondStep.NotNow, "the stored settings can't be read, so HomePort can't tell") { Readable = false },
        new(SecondStep.NotNow, "the provider was changed or switched off since, and its second step may have counted before; a new session goes by what it is now") { Saved = true },
        new(SecondStep.None, "nobody trusts its second step") { Trusted = false },
        new(SecondStep.None, "it's switched off") { On = false },
        new(SecondStep.NotNow, "what counts was switched off since") { Sso = SsoCounts.SwitchedOffSince },
        new(SecondStep.Has, "the provider says it's the link's") { Document = SaysWho.Theirs },
        new(SecondStep.None, "the provider says it's another one") { Document = SaysWho.Another },
        new(SecondStep.Has, "it was the link's when it last answered") { Remembered = SaysWho.Theirs },
        new(SecondStep.None, "it was another one when it last answered") { Remembered = SaysWho.Another },
        new(SecondStep.Has, "it never answered, and its settings are the link's") { Fits = true },
        new(SecondStep.NotNow, "HomePort can't tell"),
    ];

    public static SecondStep Answer(SecondStepFacts facts) => Table.First(rule => rule.Matches(facts)).Answer;
}
