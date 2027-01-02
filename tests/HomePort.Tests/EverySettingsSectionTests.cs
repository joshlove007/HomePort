using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The rules for settings that can't be read, for every section there is, so a new one follows them too.</summary>
public sealed class EverySettingsSectionTests : IDisposable
{
    // Fits no setting's type.
    private const string Unreadable = "[[[]]]";

    private readonly SigninFixture _fixture = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    /// <summary>Every section with the classes it's read as, one provider's included.</summary>
    private static IEnumerable<(string Section, Type Type)> Sections() =>
        SettingsCheck.KnownSections.SelectMany(s => s.Select(type => (s.Key, type))).Append((OidcProviderSettings.SectionFor("generic"), typeof(OidcProviderSettings)));

    private static IEnumerable<(string Section, Type Type)> Repairable() => Sections().Where(s => s.Type.IsSubclassOf(typeof(ReadableWhenDamaged)));

    private static List<string> Fields(Type type) =>
        [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.SetMethod?.IsPublic == true && p.GetCustomAttribute<JsonIgnoreAttribute>() is null && p.GetCustomAttribute<JsonExtensionDataAttribute>() is null)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))];

    private static JsonObject Defaults(Type type) => JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, JsonSerializerOptions.Web)!.AsObject();

    /// <summary>
    /// A field that isn't there is as unknown as one that can't be read, and what HomePort doesn't know is kept. Only the directory
    /// groups are newer than the section they're in, so without them there never were any.
    /// </summary>
    [Fact]
    public async Task What_is_missing_is_as_strict_as_when_nothing_can_be_read()
    {
        var wrong = new List<string>();
        foreach (var (section, type) in Repairable())
        {
            var strict = await ToRepairAsync(section, type, "{");
            foreach (var field in Fields(type))
            {
                var repaired = await ToRepairAsync(section, type, $$$"""{"{{{field}}}":{{{Unreadable}}},"newer":{"a":1}}""");
                wrong.AddRange(Fields(type).Where(f => !JsonNode.DeepEquals(strict[f], repaired[f]) && ((section, f) != (LdapSettings.Section, "groups") || field == f)).Select(f => $"{section} without {field}: {f} is {repaired[f]?.ToJsonString()}"));
                if (repaired["newer"]?["a"]?.GetValue<int>() != 1)
                {
                    wrong.Add($"{section} without {field}: an unknown field is gone");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>What only makes sense with the field that's lost becomes strict too; everything else stays as it was.</summary>
    [Fact]
    public async Task One_field_that_cant_be_read_leaves_the_others()
    {
        string[] together =
        [
            "ldap.useStartTls: useSsl", "oidc.defaultGroupId: autoCreateUsers", "oidc.groupMappings: autoCreateUsers",
            "oidc.generic.twoFactor: trustProviderTwoFactor",
            "oidc.defaultGroupId: enabled", "oidc.groupMappings: enabled", "oidc.groupClaim: enabled", "oidc.groupMappingMode: enabled", "oidc.updateGroupsOnLogin: enabled",
            "sso.jellyfin.url: enabled", "sso.jellyfin.disableCertCheck: enabled", "sso.jellyfin.useCustomCertificate: enabled",
            "sso.seerr.url: enabled", "sso.seerr.authType: enabled", "sso.seerr.disableCertCheck: enabled", "sso.seerr.useCustomCertificate: enabled",
            // A new setting of a provider counts as one that decides something, until it's said here and there that it doesn't.
            .. Fields(typeof(OidcProviderSettings)).Except(["enabled", "name", "clientSecretExpires"]).Select(field => $"oidc.generic.{field}: enabled"),
        ];
        var changed = new List<string>();
        foreach (var (section, type) in Repairable())
        {
            var stored = Defaults(type);
            if (stored.ContainsKey("enabled"))
            {
                stored["enabled"] = true;
            }

            foreach (var field in Fields(type))
            {
                var damaged = (JsonObject)stored.DeepClone();
                damaged[field] = JsonNode.Parse(Unreadable);
                var repaired = await ToRepairAsync(section, type, damaged.ToJsonString());
                changed.AddRange(Fields(type).Where(f => f != field && !JsonNode.DeepEquals(stored[f], repaired[f])).Select(f => $"{section}.{field}: {f}"));
            }
        }

        Assert.Equal(together.Order(StringComparer.Ordinal), changed.Order(StringComparer.Ordinal));
    }

    /// <summary>As older versions, the import or a cleared text field saved them: with fewer fields, or null for no text.</summary>
    [Fact]
    public void What_was_really_saved_can_be_read()
    {
        var wrong = new List<string>();
        foreach (var (section, type) in Sections())
        {
            var stored = Defaults(type);
            Check("the defaults", stored);
            foreach (var text in type.GetProperties().Where(p => p.PropertyType == typeof(string) && p.GetCustomAttribute<DecidesAttribute>() is null))
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(text.Name);
                if (stored.ContainsKey(name))
                {
                    stored[name] = null;
                }
            }

            Check("no texts", stored);
            if (!type.IsSubclassOf(typeof(CheckedSettings)))
            {
                Check("nothing", []);
            }

            void Check(string what, JsonObject json)
            {
                if (!SettingsCheck.CanBeRead(section, json.ToJsonString()))
                {
                    wrong.Add($"{section} ({type.Name}): {what}");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The import never writes over what HomePort can't read, nor over the secrets that go with it. The config API may repair what
    /// doesn't decide who signs in, if all of it can be read afterwards.
    /// </summary>
    [Fact]
    public async Task The_import_leaves_every_section_it_cant_read_and_the_config_API_only_repairs_whole_ones()
    {
        var damaged = SettingsMap.Settings.Select(rule => rule.Section).Distinct().ToDictionary(section => section, Damage);
        var secrets = SettingsMap.Secrets.Select(rule => rule.Name).Where(name => damaged.ContainsKey(SettingsMap.SectionOfSecret(name))).ToList();
        Assert.Contains("sso.jellyfin.apiKey", secrets);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            await db.Settings.ExecuteDeleteAsync(Ct);
            db.Settings.AddRange(damaged.Select(s => new SettingsSection { Name = s.Key, Json = s.Value, Updated = DateTime.UtcNow.AddDays(-1) }));
            await db.SaveChangesAsync(Ct);
        });
        await _fixture.WithScopeAsync(async services =>
        {
            foreach (var secret in secrets)
            {
                await services.GetRequiredService<SecretStore>().SetAsync(secret, "before", Ct);
            }

            return true;
        });

        using var organizr = new OrganizrFixture();
        var report = await OrganizrImportTests.RunAsync(_fixture.Factory, organizr, apply: true);
        Assert.True(report.Applied);
        await UnchangedAsync("the import", _ => true);
        Assert.All(damaged.Keys, section => Assert.Single(report.Warnings, w => w.Message.StartsWith($"{section}: not imported", StringComparison.Ordinal)));

        foreach (var (key, name) in SettingsMap.Settings.Select(rule => (rule.Key, rule.Section)).Concat(SettingsMap.Secrets.Where(s => secrets.Contains(s.Name)).Select(s => (s.Key, s.Name))))
        {
            foreach (var value in new JsonNode[] { "made-up", 7, true })
            {
                var error = await _fixture.WithScopeAsync(async services =>
                {
                    var plan = new ConfigPlan();
                    return plan.Add(key, value.DeepClone()) ?? await plan.ApplyAsync(services.GetRequiredService<HomePortDb>(), services.GetRequiredService<SecretStore>(), DateTime.UtcNow, Ct);
                });
                Assert.False(error is null && secrets.Contains(name) && SettingsCheck.NeedsItsPage(SettingsMap.SectionOfSecret(name)), key);
            }
        }

        await UnchangedAsync("the config API", SettingsCheck.NeedsItsPage);
        var repaired = await _fixture.WithScopeAsync(async services =>
            (await services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().ToListAsync(Ct)).Where(s => damaged.TryGetValue(s.Name, out var json) && s.Json != json).ToList());
        Assert.NotEmpty(repaired);
        Assert.All(repaired, s => Assert.True(SettingsCheck.CanBeRead(s.Name, s.Json), s.Name));

        Task<bool> UnchangedAsync(string who, Func<string, bool> looksAt) => _fixture.WithScopeAsync(async services =>
        {
            var stored = await services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.Json, Ct);
            var changed = damaged.Where(s => looksAt(s.Key)).Where(s => stored.GetValueOrDefault(s.Key) != s.Value).Select(s => s.Key).ToList();
            foreach (var secret in secrets.Where(s => looksAt(SettingsMap.SectionOfSecret(s))))
            {
                if (await services.GetRequiredService<SecretStore>().GetAsync(secret, Ct) != "before")
                {
                    changed.Add(secret);
                }
            }

            Assert.True(changed.Count == 0, $"{who} changed {string.Join(", ", changed)}");
            return true;
        });

        static string Damage(string section) =>
            SettingsCheck.TypesOf(section).SelectMany(Fields).Select(field => $$"""{"{{field}}":{{Unreadable}}}""").FirstOrDefault(json => !SettingsCheck.CanBeRead(section, json)) ?? "[]";
    }

    /// <summary>What an import saved isn't taken for damaged by the next one.</summary>
    [Fact]
    public async Task Everything_an_import_saves_can_be_read()
    {
        using var organizr = new OrganizrFixture();
        Assert.True((await OrganizrImportTests.RunAsync(_fixture.Factory, organizr, apply: true)).Applied);
        var unreadable = await _fixture.WithScopeAsync(async services =>
            (await services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().ToListAsync(Ct)).Where(s => !SettingsCheck.CanBeRead(s.Name, s.Json)).Select(s => s.Name).ToList());
        Assert.Empty(unreadable);
        var again = await OrganizrImportTests.RunAsync(_fixture.Factory, organizr, apply: false);
        Assert.DoesNotContain(again.Warnings, w => w.Message.Contains("not imported. HomePort can't read", StringComparison.Ordinal));
    }

    private Task<JsonObject> ToRepairAsync(string section, Type type, string json) =>
        (Task<JsonObject>)typeof(EverySettingsSectionTests).GetMethod(nameof(RepairAsync), BindingFlags.NonPublic | BindingFlags.Instance)!.MakeGenericMethod(type).Invoke(this, [section, json])!;

    private async Task<JsonObject> RepairAsync<T>(string section, string json)
        where T : ReadableWhenDamaged, new()
    {
        await _fixture.Factory.UpdateAsync(async db =>
        {
            await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
            db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync(Ct);
        });
        var settings = await _fixture.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetToRepairAsync<T>(section, Ct));
        Assert.True(settings.Damaged, $"{section}: {json}");
        return JsonSerializer.SerializeToNode(settings, JsonSerializerOptions.Web)!.AsObject();
    }
}
