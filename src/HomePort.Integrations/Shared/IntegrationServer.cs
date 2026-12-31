using System.Diagnostics.CodeAnalysis;

namespace HomePort.Integrations;

/// <summary>
/// Where an app lives and how to talk to it, taken from a widget's settings: the base URL (normalized), whether to
/// skip TLS verification (<c>&lt;app&gt;DisableCertCheck</c>), whether to trust the uploaded CA
/// (<c>&lt;app&gt;UseCustomCertificate</c>) and the request timeout.
/// </summary>
public sealed record IntegrationServer
{
    private IntegrationServer(Uri baseUri, bool disableCertCheck, bool useCustomCertificate, TimeSpan? timeout)
    {
        BaseUri = baseUri;
        DisableCertCheck = disableCertCheck;
        UseCustomCertificate = useCustomCertificate;
        Timeout = timeout;
    }

    /// <summary>The app's base URL, always ending in <c>/</c> so relative request paths (no leading slash) keep any sub-path.</summary>
    public Uri BaseUri { get; }

    public bool DisableCertCheck { get; }

    public bool UseCustomCertificate { get; }

    /// <summary>The whole request's timeout; null means <see cref="IntegrationHttp.DefaultTimeout"/>.</summary>
    public TimeSpan? Timeout { get; }

    /// <summary>
    /// The server for <paramref name="url"/>, or null when it's empty or not a usable http(s) URL. A URL without a
    /// scheme gets <c>http://</c>; spaces and trailing slashes are removed.
    /// </summary>
    public static IntegrationServer? Create(string? url, bool disableCertCheck = false, bool useCustomCertificate = false, TimeSpan? timeout = null) =>
        TryNormalize(url, out var baseUri) ? new IntegrationServer(baseUri, disableCertCheck, useCustomCertificate, timeout) : null;

    /// <summary>The normalized form of a configured base URL, with a trailing <c>/</c>.</summary>
    public static bool TryNormalize(string? url, [NotNullWhen(true)] out Uri? baseUri)
    {
        baseUri = null;
        var text = string.Concat((url ?? string.Empty).Where(c => !char.IsWhiteSpace(c))).TrimEnd('/');
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text + "/", UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            !HasValidHost(parsed) || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        baseUri = parsed;
        return true;
    }

    /// <summary>
    /// Whether the address names a host with an ASCII form: <see cref="Uri"/> accepts some that have none, and only throws
    /// when a request needs it. (HomePort's own code has this as <c>HostNames</c>, which this project can't see.)
    /// </summary>
    internal static bool HasValidHost(Uri uri)
    {
        try
        {
            return uri.IdnHost is { Length: > 0 } host && host.All(char.IsAscii);
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}
