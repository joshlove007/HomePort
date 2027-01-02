using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace HomePort.Tests.Oidc;

/// <summary>
/// Everything that writes the sign-in settings has to hold back the group mappings that wait for an Admin
/// (<c>OidcAdminRights.Holding</c>), or can't change a mapping. This lists who may write them, so a new one is looked at.
/// </summary>
public sealed partial class SignInSettingsWritersTests
{
    /// <summary>How often each file writes a section that is, or could be, one of sign-in's, and why that's fine.</summary>
    private static readonly Dictionary<string, (int Times, string Why)> Writers = new(StringComparer.Ordinal)
    {
        // The ones that change mappings, and hold back.
        ["HomePort.Web/Auth/Oidc/OidcAdminActions.cs"] = (5, "the pages, the admin API and Connect SHIP: WithShared and HoldAfter; a Co-Admin changes only the redirect; the import's Holding"),
        ["HomePort.Web/Auth/Oidc/HeldMappings.cs"] = (2, "takes one out of what waits, after an Admin's yes"),
        ["HomePort.Web/Settings/ConfigUpdate.cs"] = (1, "the config API: Holding, after ConfigPlan"),
        ["HomePort.Web/Settings/ConfigPlan.cs"] = (2, "only ConfigUpdate runs it, which holds back after it in the same transaction; a token can't change a mapping"),
        ["HomePort.Import/OrganizrImport.Settings.cs"] = (4, "the import: HoldBackMappings, after all sections; two are what it couldn't map"),

        // Sign-in's settings, without a mapping changing.
        ["HomePort.Web/Settings/SettingsApiEndpoints.SingleSignOn.cs"] = (1, "the second step's trust only, on what was just saved and read again"),
        ["HomePort.Web/Components/Admin/UserAttributesSection.razor"] = (1, "the attributes only"),
        ["HomePort.Web/Auth/Oidc/OidcConnection.cs"] = (1, "the time of the last change only, at the start"),
        ["HomePort.Web/Backups/PendingRestore.cs"] = (3, "a restore brings mappings and what waits back together; it takes out the time, and keeps sections that aren't sign-in's"),

        // Never one of sign-in's sections.
        ["HomePort.Data/SettingsStore.cs"] = (4, "the store itself"),
        ["HomePort.Data/NewInstallDefaults.cs"] = (2, "profile pictures"),
        ["HomePort.Data/SharedAccessStamp.cs"] = (1, "its own stamp"),
        ["HomePort.Data/TabSandboxMigration.cs"] = (1, "its own mark"),
        ["HomePort.Import/OrganizrImport.Made.cs"] = (3, "what the import made"),
        ["HomePort.Import/OrganizrImport.People.cs"] = (2, "the gate's reload stamp"),
        ["HomePort.Web/Address/AddressSettings.cs"] = (2, "undoes an ITriedSetting, which is HTTPS"),
        ["HomePort.Web/Address/AddressChanges.cs"] = (1, "saves an ITriedSetting, which is HTTPS"),
        ["HomePort.Web/Admin/SettingsRepair.cs"] = (1, "Set it up again, for Jellyfin's and Seerr's sign-on"),
        ["HomePort.Web/Auth/Oidc/OidcSignInTimes.cs"] = (1, "when people signed in, a section of its own"),
        ["HomePort.Web/Components/Admin/PortalSettingsPage.razor"] = (1, "the installable app"),
        ["HomePort.Web/Homepage/Widgets/CustomHtml/CustomHtmlAdmin.cs"] = (1, "a homepage card"),
        ["HomePort.Web/Hosting/UndatedEntries.cs"] = (2, "what it has looked through, a section of its own"),
    };

    // A row written by hand, or a section saved through the store, whatever it's called there.
    [GeneratedRegex("""
        \w\.Json(?:\s*=(?![=>])|\s*,[^()]*\)\s*=(?![=>]))|\bnew\s+SettingsSection\b|\bINTO\s+"?Settings\b|\bUPDATE\s+"?Settings\b|SetProperty\(\s*\w+\s*=>\s*\w+\.Json\b|
        (?:[sS]ettings|[sS]tore|[sS]ettings[sS]tore|SettingsStore>\(\)|new\s+SettingsStore\([^()]*\))\.(?:Save(?:Whole)?|Write)Async(?:<[^>]+>)?\(\s*(?<section>[^,()]+(?:\([^()]*\))?)\s*,
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.ExplicitCapture)]
    private static partial Regex Write();

    [Fact]
    public void Every_writer_of_sign_in_settings_is_known()
    {
        var root = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "..", "src");
        var found = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Select(f => (Name: Path.GetRelativePath(root, f).Replace('\\', '/'), File: f))
            .Where(f => !f.Name.Contains("/obj/", StringComparison.Ordinal) && !f.Name.Contains("/bin/", StringComparison.Ordinal))
            .Select(f => (f.Name, Times: Write().Matches(File.ReadAllText(f.File)).Count(m => CouldBe(m.Groups["section"]))))
            .Where(f => f.Times > 0)
            .ToDictionary(f => f.Name, f => f.Times, StringComparer.Ordinal);

        var wrong = found.Where(f => !Writers.TryGetValue(f.Key, out var known) || known.Times != f.Value).Select(f => $"{f.Key}: {f.Value}")
            .Concat(Writers.Keys.Except(found.Keys).Select(name => $"{name}: none any more")).Order(StringComparer.Ordinal).ToList();
        Assert.True(wrong.Count == 0, "These write settings in a way this test doesn't know. If sign-in's mappings can change there, hold back what waits for an Admin " +
            "(OidcAdminRights.Holding) in the same transaction. Then put the file here with the reason.\n" + string.Join("\n", wrong));
    }

    // A section named by another class can't be one of sign-in's; a variable could.
    private static bool CouldBe(System.Text.RegularExpressions.Group section) =>
        !section.Success || section.Value.Trim() is var name && (name.Contains("Oidc", StringComparison.Ordinal) || !Named().IsMatch(name));

    [GeneratedRegex(@"^(\w+\.)*\w*Section\w*(\([^()]*\))?$", RegexOptions.ExplicitCapture)]
    private static partial Regex Named();

    private static string Here([CallerFilePath] string path = "") => path;
}
