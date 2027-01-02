using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Mail;

/// <summary>
/// The SMTP server HomePort sends email through (settings section <c>mail</c>, edited on <c>/admin/email</c>). The
/// password is the secret <see cref="PasswordSecret"/>, or a <c>file:</c> reference in <see cref="PasswordFile"/>.
/// </summary>
internal sealed class MailSettings : ReadableWhenDamaged
{
    public const string Section = "mail";
    public const string PasswordSecret = "mail.password";

    public const string SecurityNone = "none";
    public const string SecurityStartTls = "starttls";
    public const string SecurityTls = "tls";

    /// <summary>The SMTP server's host name. Empty means email isn't set up.</summary>
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    /// <summary><see cref="SecurityStartTls"/> (port 587), <see cref="SecurityTls"/> (port 465) or <see cref="SecurityNone"/>.</summary>
    [Decides]
    public string Security { get; set; } = SecurityStartTls;

    /// <summary>Whether <paramref name="security"/> is a kind of connection HomePort can make. It never guesses at any other: that would be one without TLS.</summary>
    public static bool KnowsSecurity(string? security) => security is SecurityNone or SecurityStartTls or SecurityTls;

    protected override bool IsWhole(JsonElement stored) => KnowsSecurity(Security);

    protected override void StayStrict(IReadOnlySet<string> missing)
    {
        if (!KnowsSecurity(Security))
        {
            NotKnown(nameof(Security));
            Security = SecurityStartTls;
        }
    }

    /// <summary>Sign in to the server as this user; empty sends without signing in (a relay that trusts HomePort's address).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Optional <c>file:/run/secrets/...</c> to read the password from instead of storing it.</summary>
    public string PasswordFile { get; set; } = string.Empty;

    public string FromAddress { get; set; } = string.Empty;

    public string FromName { get; set; } = "HomePort";

    /// <summary>
    /// Check the server's certificate against the CA uploaded on the homepage settings page instead of the system's
    /// roots (for a server with a home-made certificate). The host name is still checked.
    /// </summary>
    public bool UseCustomCertificate { get; set; }

    /// <summary>
    /// The address links in emails point at, for example <c>https://homepage.example.com</c>. Empty uses the
    /// <c>HomePort__PublicUrl</c> setting. Never taken from a request: a forged Host header must not decide where a
    /// password reset link goes.
    /// </summary>
    public string PortalUrl { get; set; } = string.Empty;

    /// <summary>A server and a sender: enough to send.</summary>
    [JsonIgnore]
    public bool IsConfigured => Host?.Trim().Length > 0 && MailAddresses.IsUsable(FromAddress);

    /// <summary>Where links in emails point: <see cref="PortalUrl"/>, else <paramref name="publicUrl"/>; null when neither is an http(s) address.</summary>
    public Uri? LinkBase(string? publicUrl) => ParseBase(PortalUrl) ?? ParseBase(publicUrl);

    internal static Uri? ParseBase(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.HasValidHost() &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/")
            : null;
}
