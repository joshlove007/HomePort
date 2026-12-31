using System.Globalization;
using System.Text;

namespace HomePort.Import;

public enum ImportSeverity
{
    /// <summary>Worth knowing, nothing to do.</summary>
    Info,

    /// <summary>Something was changed, skipped or is weaker than HomePort's defaults; check it.</summary>
    Warning,
}

public sealed record ImportWarning(ImportSeverity Severity, string Message);

/// <summary>Rows of one kind: how many were read from Organizr and what happened to them.</summary>
public sealed class ImportCount(string what)
{
    public string What { get; } = what;

    public int Read { get; set; }

    public int Created { get; set; }

    public int Updated { get; set; }

    public int Skipped { get; set; }

    /// <summary>HomePort's own rows of this kind, which the import leaves as they are.</summary>
    public int Kept { get; set; }
}

/// <summary>One line of "what maps where", for example <c>authBackendHost</c> to <c>settings ldap.hosts</c>.</summary>
public sealed record ImportMapping(string From, string To);

/// <summary>
/// What an import did, or (for a dry run) would do. Holds names, counts and messages only, never a secret value, so it
/// can be shown, logged and printed.
/// </summary>
public sealed class ImportReport
{
    /// <summary>False for a dry run: nothing was written.</summary>
    public bool Applied { get; set; }

    public List<ImportCount> Counts { get; } = [];

    public List<ImportMapping> Mappings { get; } = [];

    public List<ImportWarning> Warnings { get; } = [];

    /// <summary>Who gets into which group set up in HomePort; an import needs the Admin's yes for it.</summary>
    public List<ImportJoining> Joining { get; } = [];

    /// <summary>Stands for exactly <see cref="Joining"/>; null when it's empty.</summary>
    public string? JoiningKey => ImportJoining.KeyOf(Joining);

    /// <summary>Config keys kept verbatim in the <c>unmapped</c> settings section.</summary>
    public List<string> UnmappedKeys { get; } = [];

    /// <summary>Names of the secrets stored in HomePort's secret store (never their values).</summary>
    public List<string> Secrets { get; } = [];

    /// <summary>
    /// Names of stored secrets HomePort doesn't read (<see cref="SecretsInUse.IsKeptButUnused"/>): kept so nothing is
    /// lost, and an Admin can delete them.
    /// </summary>
    public List<string> UnusedSecrets { get; } = [];

    public ImportCount Count(string what)
    {
        var count = Counts.Find(c => c.What == what);
        if (count is null)
        {
            count = new ImportCount(what);
            Counts.Add(count);
        }

        return count;
    }

    public void Warn(string message) => Warnings.Add(new ImportWarning(ImportSeverity.Warning, message));

    public void Info(string message) => Warnings.Add(new ImportWarning(ImportSeverity.Info, message));

    /// <summary>Plain text for the command line.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        text.AppendLine(Applied ? "Import applied." : "Dry run: nothing was written. Run again with --apply to import.");
        text.Append(JoiningText());
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{"What",-22} {"Read",6} {"Create",7} {"Update",7} {"Skip",6} {"Kept",6}");
        foreach (var count in Counts)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{count.What,-22} {count.Read,6} {count.Created,7} {count.Updated,7} {count.Skipped,6} {count.Kept,6}");
        }

        Section(text, "Warnings", Warnings.Where(w => w.Severity == ImportSeverity.Warning).Select(w => w.Message));
        Section(text, "Notes", Warnings.Where(w => w.Severity == ImportSeverity.Info).Select(w => w.Message));
        Section(text, "Secrets stored (values not shown)", Secrets);
        Section(text, "Secrets kept but unused by HomePort (values not shown)", UnusedSecrets);
        Section(text, "Mapped", Mappings.Select(m => $"{m.From} -> {m.To}"));
        Section(text, "Kept in the unmapped settings bag", UnmappedKeys.Count == 0 ? [] : [string.Join(", ", UnmappedKeys)]);
        return text.ToString();
    }

    /// <summary>Everyone who gets into a group set up in HomePort, and before an import how to agree to it. Empty when nobody does.</summary>
    public string JoiningText()
    {
        if (Joining.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        text.AppendLine();
        text.AppendLine(Applied ? "People from Organizr who are in groups set up in HomePort now:" : "People from Organizr who would get into groups set up in HomePort:");
        foreach (var line in Joining.SelectMany(j => j.Lines()))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {line}");
        }

        if (!Applied)
        {
            text.AppendLine("If they should, add --let-people-join <group name> to --apply, once for each group. If not, move them to another group in Organizr first.");
        }

        return text.ToString();
    }

    private static void Section(StringBuilder text, string title, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        if (list.Count == 0)
        {
            return;
        }

        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{title}:");
        foreach (var line in list)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  - {line}");
        }
    }
}
