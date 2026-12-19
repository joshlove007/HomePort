using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// What each channel sends for an alert. Only the alert's own fields go in: its words, account name, address, count
/// and time. The webhook body is signed with HMAC-SHA256 under the stored secret (<see cref="SignatureHeader"/>).
/// </summary>
internal static class SecurityAlertPayload
{
    public const string SignatureHeader = "X-HomePort-Signature-256";
    public const string EventHeader = "X-HomePort-Event";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The webhook's JSON body, as UTF-8 bytes (the exact bytes the signature covers).</summary>
    public static byte[] Webhook(SecurityAlert alert) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        id = alert.Id,
        @event = SecurityAlert.Key(alert.Event),
        title = alert.Title,
        text = alert.Text,
        time = alert.Time,
        account = alert.Account is null ? null : AuditAlerts.Name(alert.Account),
        address = alert.Address,
        count = alert.Count,
        test = alert.Event == SecurityEvent.Test,
        source = "HomePort",
    }, Json);

    /// <summary><c>sha256=</c> and the lower-case hex HMAC-SHA256 of <paramref name="body"/> under <paramref name="secret"/>.</summary>
    public static string Sign(byte[] body, string secret) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>ntfy's JSON publish body (docs.ntfy.sh, "Publish as JSON"), posted to the server's root.</summary>
    public static byte[] Ntfy(SecurityAlert alert, string topic) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        topic,
        title = $"HomePort: {alert.Title}",
        message = alert.Text,
        priority = alert.Event == SecurityEvent.Test ? 3 : 4,
        tags = new[] { alert.Event == SecurityEvent.Test ? "white_check_mark" : "warning" },
    }, Json);

    public static string EmailSubject(SecurityAlert alert) => $"HomePort security alert: {alert.Title}";

    public static string EmailBody(SecurityAlert alert, Uri? linkBase)
    {
        var text = new StringBuilder()
            .AppendLine(alert.Text)
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"When: {alert.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC");
        if (linkBase is not null)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Audit log: {Mail.Mailer.Link(linkBase, "admin/audit")}");
        }

        return text
            .AppendLine()
            .Append("You get this email because an Admin chose you on HomePort's Security alerts page.")
            .ToString();
    }
}
