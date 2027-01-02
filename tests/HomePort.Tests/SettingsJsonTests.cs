using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Tests;

/// <summary>The one way stored settings are parsed, and that there's no second one.</summary>
public sealed partial class SettingsJsonTests
{
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"a":"\ud800"}""")]
    [InlineData("""{"a":{"b":[1,{"\udc00":1}]}}""")]
    [InlineData("""["\ud800"]""")]
    [InlineData("\"\\ud800\"")]
    public void What_cant_be_read_is_one_kind_of_error(string json)
    {
        Assert.ThrowsAny<JsonException>(() => SettingsJson.Parse(json));
        Assert.Null(SettingsJson.ParseObject(json));
    }

    [Theory]
    [InlineData("""{"a":1,"b":"x","c":null,"d":[true,{"e":1.50}],"f":"2027-01-02T03:04:05Z"}""")]
    [InlineData("""{"\ud83d\ude00":"\ud83d\ude00"}""")]
    [InlineData("{}")]
    public void What_can_be_read_is_all_there(string json)
    {
        var parsed = SettingsJson.ParseObject(json)!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), parsed), parsed.ToJsonString());
        Assert.Equal(JsonNode.Parse(json)!.ToJsonString(), parsed.ToJsonString());
    }

    [Fact]
    public void Values_are_read_as_from_any_JSON()
    {
        var parsed = SettingsJson.ParseObject("""{"when":"2027-01-02T03:04:05Z","Name":"a","name":"b","name":"c"}""", new JsonNodeOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal(new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc), parsed["when"]!.GetValue<DateTime>());
        // The last one counts, as in the settings classes.
        Assert.Equal((2, "c"), (parsed.Count, (string?)parsed["NAME"]));
        Assert.Null(SettingsJson.Parse("null"));
        Assert.Null(SettingsJson.ParseObject("[]"));
    }

    // Everything here reads something else than stored settings. Another use of these in one of the files needs a look too, so the
    // number of them is part of it.
    private static readonly Dictionary<string, (int Count, string Reads)> Others = new(StringComparer.Ordinal)
    {
        ["HomePort.Data/SettingsJson.cs"] = (2, "the one place"),
        ["HomePort.Web/AdminApi/ApiBody.cs"] = (1, "a request"),
        ["HomePort.Web/Auth/CompatToken.cs"] = (2, "a token"),
        ["HomePort.Web/Auth/Oidc/IdTokenValidator.cs"] = (1, "a provider's token"),
        ["HomePort.Web/Auth/Oidc/OidcFlow.cs"] = (3, "a provider's claims"),
        ["HomePort.Web/Auth/Oidc/OidcHttp.cs"] = (1, "a provider's answer"),
        ["HomePort.Web/Auth/ShipDirectory/ShipActivity.cs"] = (1, "SHIP's answer"),
        ["HomePort.Web/Auth/ShipDirectory/ShipFeed.cs"] = (1, "SHIP's answer"),
        ["HomePort.Web/Compat/AuthCompatEndpoints.cs"] = (1, "a request"),
        ["HomePort.Web/Compat/CompatBody.cs"] = (1, "a request"),
        ["HomePort.Web/Compat/ConfigCompatEndpoints.cs"] = (2, "a request"),
        ["HomePort.Web/Components/Admin/LogbookPage.razor"] = (2, "a logbook entry"),
        ["HomePort.Web/Dock/DockManifest.cs"] = (1, "an app's manifest"),
        ["HomePort.Web/Gate/Proxy/GateApiEndpoints.cs"] = (1, "a request"),
        ["HomePort.Web/Health/UpdateCheck.cs"] = (1, "the release list"),
        ["HomePort.Web/Homepage/Widgets/Donate/DonateWidget.razor.cs"] = (1, "a request"),
        ["HomePort.Web/Homepage/Widgets/Requests/RequestGate.cs"] = (1, "a request"),
        ["HomePort.Web/Logbook/LogbookJson.cs"] = (1, "a logbook entry"),
        ["HomePort.Web/Logbook/LogbookReport.cs"] = (2, "a logbook entry"),
        ["HomePort.Web/Mcp/McpEndpoints.cs"] = (1, "a request"),
        ["HomePort.Web/Mcp/McpTools.cs"] = (2, "a plan"),
        ["HomePort.Web/Plugins/ShuckStop/ShuckStopRunner.cs"] = (1, "the feed"),
        ["HomePort.Web/Tabs/DashboardImport.cs"] = (1, "another dashboard's file"),
        ["HomePort.Web/Users/Identity/IdentityPreviews.cs"] = (2, "a provider's claims"),
    };

    /// <summary>
    /// Settings are parsed by <see cref="SettingsJson"/> only: .NET's own way reads names and texts late, and every place that used it
    /// failed in its own way. HomePort.Integrations reads other apps' answers and never sees what's stored.
    /// </summary>
    [Fact]
    public void Nothing_else_parses_stored_settings()
    {
        var source = Path.Combine(RepositoryRoot(), "src");
        var found = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".cs" or ".razor")
            .Select(file => (Name: Path.GetRelativePath(source, file).Replace('\\', '/'), File: file))
            .Where(file => !file.Name.StartsWith("HomePort.Integrations/", StringComparison.Ordinal) && !file.Name.Contains("/obj/", StringComparison.Ordinal) && !file.Name.Contains("/bin/", StringComparison.Ordinal))
            .Select(file => (file.Name, Count: Parses().Count(File.ReadAllText(file.File))))
            .Where(file => file.Count > 0)
            .ToDictionary(file => file.Name, file => file.Count, StringComparer.Ordinal);

        Assert.Contains("HomePort.Data/SettingsJson.cs", found.Keys);
        var wrong = found.Where(file => !Others.TryGetValue(file.Key, out var known) || known.Count != file.Value).Select(file => $"{file.Key}: {file.Value}")
            .Concat(Others.Keys.Except(found.Keys).Select(name => $"{name}: none any more")).Order(StringComparer.Ordinal).ToList();
        Assert.True(wrong.Count == 0, "Read stored settings with SettingsJson. If this reads something else, add it to the list with what it reads:\n" + string.Join("\n", wrong));
    }

    [GeneratedRegex(@"\bJson(?:Node|Document|Object|Array|Element)\s*\.\s*(?:Try)?Parse(?:Async|Value)?\s*\(")]
    private static partial Regex Parses();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }
}
