namespace HomePort.Parity;

/// <summary>
/// A documented difference between HomePort and Organizr, and what it lets the comparison overlook. Every entry names
/// the spec section that documents it; add one here (never inline in a case) when the spec adds a divergence.
/// </summary>
public sealed record Divergence(string Id, string Spec, string Reason)
{
    /// <summary>JSON property names, anywhere in the body, that may be missing from (or only present in) one side.</summary>
    public IReadOnlyList<string> IgnoredFields { get; init; } = [];

    /// <summary>Cookie names that are not compared. A trailing <c>*</c> matches a prefix.</summary>
    public IReadOnlyList<string> IgnoredCookies { get; init; } = [];

    /// <summary>Cookies HomePort may mark stricter than Organizr: HttpOnly, Secure, or a SameSite Organizr leaves out.</summary>
    public IReadOnlyList<string> StricterCookies { get; init; } = [];

    /// <summary>Cookies whose domain isn't compared: Organizr's parent-domain and host pair may be one host-only cookie in HomePort.</summary>
    public IReadOnlyList<string> AnyDomainCookies { get; init; } = [];

    /// <summary>JSON paths (<c>$.response.data...</c>) of objects where HomePort may leave out members the baseline has.</summary>
    public IReadOnlyList<string> SubsetPaths { get; init; } = [];

    /// <summary>JSON paths whose values aren't compared. The member must still be there on both sides.</summary>
    public IReadOnlyList<string> IgnoredPaths { get; init; } = [];

    /// <summary>JSON paths that may be missing from (or only present in) one side. Where both have them, they're compared.</summary>
    public IReadOnlyList<string> OptionalPaths { get; init; } = [];

    /// <summary>Statuses HomePort may answer instead of Organizr's. When it does, the bodies aren't compared.</summary>
    public IReadOnlyList<int> HomePortStatuses { get; init; } = [];

    public override string ToString() => $"{Id} ({Spec})";

    internal static bool Matches(IEnumerable<string> patterns, string name) =>
        patterns.Any(p => p.EndsWith('*') ? name.StartsWith(p[..^1], StringComparison.Ordinal) : name == p);
}

/// <summary>What one parity case compares beyond status, envelope, JSON shape, content type and cookies.</summary>
public sealed record ParityRules
{
    public static ParityRules Default { get; } = new();

    /// <summary>Compare <c>response.message</c> too. compatibility.md §E lets messages differ unless a case says otherwise.</summary>
    public bool CompareMessage { get; init; } = true;

    /// <summary>Dotted JSON paths whose values must be equal (not only of the same type).</summary>
    public IReadOnlyList<string> SameValues { get; init; } = [];

    /// <summary>Headers whose values must be equal on both sides (missing on both counts as equal).</summary>
    public IReadOnlyList<string> SameHeaders { get; init; } = [];

    /// <summary>Divergences that apply to this case, on top of <see cref="KnownDivergences.Always"/>.</summary>
    public IReadOnlyList<Divergence> Divergences { get; init; } = [];
}
