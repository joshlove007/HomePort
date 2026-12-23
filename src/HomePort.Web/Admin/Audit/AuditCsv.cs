using System.Globalization;
using System.Text;
using HomePort.Data;

namespace HomePort.Web.Admin.Audit;

/// <summary>Writes audit entries as CSV (RFC 4180) that is safe to open in a spreadsheet.</summary>
internal static class AuditCsv
{
    public const string Header = "Time (UTC),User id,User,Action,Result,Detail,Via";

    public static async Task WriteAsync(Stream output, IAsyncEnumerable<AuditEntry> entries, CancellationToken cancellationToken)
    {
        // The byte order mark makes Excel read the file as UTF-8.
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true) { NewLine = "\r\n" };
        await writer.WriteLineAsync(Header.AsMemory(), cancellationToken);
        await foreach (var entry in entries.WithCancellation(cancellationToken))
        {
            await writer.WriteLineAsync(Row(entry).AsMemory(), cancellationToken);
        }

        await writer.FlushAsync(cancellationToken);
    }

    public static string Row(AuditEntry entry) => string.Join(',',
        Cell(entry.Time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
        Cell(entry.UserId?.ToString(CultureInfo.InvariantCulture)),
        Cell(AuditRedaction.Redact(entry.Username)),
        Cell(entry.Action),
        Cell(AuditOutcomes.Failed(entry.Action) ? "failure" : "success"),
        Cell(AuditRedaction.Redact(entry.Detail)),
        Cell(AuditRedaction.Redact(entry.Via)));

    /// <summary>
    /// A cell a spreadsheet won't run as a formula: values starting with = + - @ (or a tab or carriage return) get a
    /// leading apostrophe. Then quoted when it holds a comma, quote or line break.
    /// </summary>
    public static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
