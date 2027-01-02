namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The request headers only HomePort may fill in: who is signed in, who the client is and what the original address was.
/// An app never gets the browser's copy of one (<see cref="IsDropped"/>, used by <see cref="GateTransforms"/>), and an
/// app's header rules can't name one (<see cref="Refusal"/>, used by <see cref="GateHeaderRules"/>). One list for both.
/// </summary>
internal static class GateRequestHeaders
{
    internal const string SignIn = "HomePort uses it to sign people in, so a rule can't change it.";
    internal const string Forwarded = "HomePort sets it from the real request, so a rule can't change it.";
    private const string Address = "only the gate says what the original address was.";

    /// <summary>A name, or the start of one; <paramref name="Why"/> no header rule may name it, or null when a rule may.</summary>
    private sealed record Entry(string Name, string? Why, bool Prefix = false);

    private static readonly Entry[] Entries =
    [
        // Identity, as apps behind proxies commonly read it.
        new("Remote-", SignIn, Prefix: true), new("X-Remote-", SignIn, Prefix: true), new("X-HomePort-", SignIn, Prefix: true),
        new("X-Organizr-", SignIn, Prefix: true), new("X-Auth-Request-", SignIn, Prefix: true), new("X-WebAuth-User", SignIn),
        // The client and the original request. UseForwardedHeaders leaves what it used in X-Original-*.
        new("Forwarded", Forwarded), new("X-Real-IP", Forwarded), new("X-Forwarded", Forwarded, Prefix: true), new("X-Original-", Forwarded, Prefix: true),
        // The original address under the names other proxies and servers give it.
        new("X-Rewrite-", Address, Prefix: true), new("X-Envoy-Original-", Address, Prefix: true), new("X-Replaced-Path", Address),
        new("X-Request-URI", Address), new("X-Request-URL", Address), new("X-Request-Path", Address), new("X-WAWS-Unencoded-URL", Address),
        // Where the app lives. Some apps under a path need an admin to tell them, so a rule may.
        new("X-Script-Name", null), new("Script-Name", null), new("X-Ingress-Path", null),
    ];

    /// <summary>The ones the gate always sets itself (YARP's <c>X-Forwarded</c> transform), replacing or removing what the browser sent.</summary>
    private static readonly HashSet<string> SetByGate = new(StringComparer.OrdinalIgnoreCase)
    {
        "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Forwarded-Prefix",
    };

    /// <summary>
    /// A request header the app never gets from the browser: one on the list, or any name with an underscore. CGI and WSGI
    /// turn both <c>Remote-User</c> and <c>Remote_User</c> into <c>HTTP_REMOTE_USER</c>, so underscores would sneak a
    /// spoofed identity past the hyphen names (nginx drops them by default for the same reason).
    /// </summary>
    public static bool IsDropped(string name) =>
        name.Contains('_', StringComparison.Ordinal) || (Find(name) is not null && !SetByGate.Contains(name));

    /// <summary>Why no header rule may name <paramref name="name"/>, or null when the list doesn't mind.</summary>
    public static string? Refusal(string name) => Find(name)?.Why;

    private static Entry? Find(string name) => Array.Find(Entries, entry => entry.Prefix
        ? name.StartsWith(entry.Name, StringComparison.OrdinalIgnoreCase)
        : name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase));
}
