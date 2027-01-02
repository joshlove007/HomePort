using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;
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
            "oidc.generic.discoveryUrl: trustProviderTwoFactor", "oidc.generic.tenantId: trustProviderTwoFactor", "oidc.generic.clientId: trustProviderTwoFactor",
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

    /// <summary>
    /// A stored secret only goes on being used when everything that says where it goes, and how, was read and is still the same. For every
    /// section with one, whatever field is lost, and with the same text typed again: nobody can tell that it's the same.
    /// </summary>
    [Fact]
    public async Task A_stored_secret_stays_only_when_where_it_goes_was_read_and_is_the_same()
    {
        // Nobody gets this one, HomePort only compares with it.
        string[] neverSent = [SelfServiceSettings.Section];
        var sections = Repairable().Concat(OidcPresets.All.Select(p => (Section: OidcProviderSettings.SectionFor(p.Id), Type: typeof(OidcProviderSettings)))).Distinct()
            .Where(s => s.Type == typeof(OidcProviderSettings) || s.Type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Any(f => f.IsLiteral && f.GetRawConstantValue() is string name && name.StartsWith(s.Section + ".", StringComparison.Ordinal)))
            .Where(s => !neverSent.Contains(s.Section)).ToList();
        Assert.Superset(new HashSet<string>([MailSettings.Section, LdapSettings.Section, "sso.jellyfin", "sso.seerr", "oidc.entra", "oidc.generic"]), sections.Select(s => s.Section).ToHashSet());

        var wrong = new List<string>();
        foreach (var (section, type) in sections)
        {
            string[] decides = type == typeof(MailSettings) ? ["host", "port", "security", "useCustomCertificate"]
                : type == typeof(LdapSettings) ? ["hosts", "useSsl", "useStartTls", "verifyCertificate"]
                : type == typeof(OidcProviderSettings) ? ["discoveryUrl", "tenantId"]
                : ["url", "disableCertCheck", "useCustomCertificate"];
            var stored = Defaults(type);
            stored[decides[0]] = decides[0] switch { "host" => "smtp.example.com", "hosts" => new JsonArray("ldap://dc.example.com"), _ => "https://app.example.com" };
            if (section == "oidc.entra")
            {
                // The address the provider has by itself.
                (stored["discoveryUrl"], stored["tenantId"]) = ("", "contoso.example.com");
            }

            var same = stored.Deserialize(type, JsonSerializerOptions.Web)!;
            if (!CredentialBindings.NeedsSecretsAgain(section, await LeftAsync(section, type, "{"), same))
            {
                wrong.Add($"{section}: kept when nothing can be read");
            }

            foreach (var field in Fields(type))
            {
                var damaged = (JsonObject)stored.DeepClone();
                damaged[field] = JsonNode.Parse(Unreadable);
                if (CredentialBindings.NeedsSecretsAgain(section, await LeftAsync(section, type, damaged.ToJsonString()), same) != decides.Contains(field))
                {
                    wrong.Add($"{section} without {field}: {(decides.Contains(field) ? "kept" : "asked for again")}");
                }

                // What stands in until the repair says nothing about what was stored.
                if (!CredentialBindings.NeedsSecretsAgain(section, await StandInAsync(section, type), same))
                {
                    wrong.Add($"{section} without {field}: kept by what stands in");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>What isn't stored was the default. The strict choice the page shows for it is a change, and where the secret goes changes with it.</summary>
    [Fact]
    public async Task A_stored_secret_was_sent_by_the_default_of_a_missing_field()
    {
        var left = (LdapSettings)await LeftAsync(LdapSettings.Section, typeof(LdapSettings), """{"enabled":true,"mode":"Both","hosts":["ldap://dc.example.com"],"verifyCertificate":true}""");
        Assert.True(left.UseSsl);
        Assert.True(CredentialBindings.NeedsSecretsAgain(LdapSettings.Section, left, FormSnapshot.Copy(left)));
        var form = FormSnapshot.Copy(left);
        form.UseSsl = false;
        Assert.False(CredentialBindings.NeedsSecretsAgain(LdapSettings.Section, left, form));
    }

    /// <summary>A field that's lost never lets anybody in, or up, who wasn't before.</summary>
    [Fact]
    public async Task Nobody_gets_in_or_up_by_a_lost_field()
    {
        // Whoever adds a setting about groups says here how it's looked at.
        var groups = Repairable().DistinctBy(s => s.Type).SelectMany(s => s.Type.GetProperties().Where(p => p.SetMethod?.IsPublic == true && p.Name.Contains("Group", StringComparison.Ordinal)).Select(p => $"{s.Type.Name}.{p.Name}"));
        Assert.Equal(
            ["LdapSettings.Groups", "OidcProviderSettings.GroupClaim", "OidcProviderSettings.GroupMappings",
                // Lost, the provider is off, and turning it on asks (ShipConnectTests.Damaged).
                "OidcProviderSettings.HeldGroups", "OidcProviderSettings.UpdateGroupsOnLogin",
                "OidcSettings.DefaultGroupId", "OidcSettings.GroupClaim", "OidcSettings.GroupMappingMode", "OidcSettings.GroupMappings", "OidcSettings.UpdateGroupsOnLogin",
                "SelfServiceSettings.RegistrationGroupId", "StepUpSettings.Groups"],
            groups.Order(StringComparer.Ordinal));

        var wrong = new List<string>();
        LdapGroups none = new([]), staff = new([new LdapGroup("CN=Staff,DC=example,DC=com", ["Staff"])]);
        foreach (var fallback in new int?[] { null, GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User })
        {
            foreach (var deny in new[] { true, false })
            {
                var ldap = Defaults(typeof(LdapSettings));
                (ldap["enabled"], ldap["mode"]) = (true, "both");
                ldap["groups"] = new JsonObject { ["enabled"] = true, ["mappings"] = new JsonObject { ["Staff"] = GroupLevels.User }, ["nestedGroups"] = true, ["defaultGroupId"] = fallback, ["denyWhenNoMatch"] = deny };
                foreach (var field in Fields(typeof(DirectoryGroupSettings)).Except(["unreadable"]))
                {
                    var damaged = (JsonObject)ldap.DeepClone();
                    damaged["groups"]![field] = JsonNode.Parse(Unreadable);
                    var left = ((LdapSettings)await LeftAsync(LdapSettings.Section, typeof(LdapSettings), damaged.ToJsonString())).Groups;
                    var (outside, inside) = (DirectoryGroupMapper.Decide(left, none), DirectoryGroupMapper.Decide(left, staff));
                    if (!left.InUse || outside.Outcome != DirectoryGroupOutcome.Deny || inside is not ({ Outcome: DirectoryGroupOutcome.Deny } or { GroupId: GroupLevels.User }) ||
                        left.DefaultGroupId is GroupLevels.Admin or GroupLevels.CoAdmin)
                    {
                        wrong.Add($"ldap.groups.{field}, default {fallback}, deny {deny}: {outside.Outcome}, {inside.Outcome} {inside.GroupId}, default {left.DefaultGroupId}");
                    }
                }
            }

            var oidc = Defaults(typeof(OidcSettings));
            (oidc["enabled"], oidc["defaultGroupId"], oidc["groupMappings"]) = (true, fallback, new JsonObject { ["Staff"] = GroupLevels.User });
            foreach (var field in new[] { "groupMappings", "groupClaim", "groupMappingMode", "updateGroupsOnLogin", "defaultGroupId" })
            {
                var damaged = (JsonObject)oidc.DeepClone();
                damaged[field] = JsonNode.Parse(Unreadable);
                var left = (OidcSettings)await LeftAsync(OidcSettings.Section, typeof(OidcSettings), damaged.ToJsonString());
                if (left.Enabled || (field is "groupMappings" or "groupClaim" or "defaultGroupId" && left.DefaultGroupId is GroupLevels.Admin or GroupLevels.CoAdmin))
                {
                    wrong.Add($"oidc.{field}, default {fallback}: on {left.Enabled}, default {left.DefaultGroupId}");
                }
            }
        }

        var provider = (OidcProviderSettings)await LeftAsync("oidc.generic", typeof(OidcProviderSettings),
            """{"enabled":true,"clientId":"homeport","discoveryUrl":[],"linkAdmins":true,"trustUsernames":true,"trustProviderTwoFactor":true,"twoFactorAcr":"mfa"}""");
        Assert.Equal((false, false, false, false, ""), (provider.Enabled, provider.LinkAdmins, provider.TrustUsernames, provider.TrustProviderTwoFactor, provider.TwoFactorAcr));
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>As older versions, the import or a cleared text field saved them: with fewer fields, or null for no text where that was ever saved.</summary>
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

            if (type.IsSubclassOf(typeof(CheckedSettings)))
            {
                Check("no texts", stored);
            }
            else if (!JsonNode.DeepEquals(stored, Defaults(type)) && SettingsCheck.CanBeRead(section, stored.ToJsonString()))
            {
                // Never saved like that, and what reads it doesn't expect it.
                wrong.Add($"{section} ({type.Name}): texts that are null");
            }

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

    /// <summary>What earlier versions really stored as null, found in settings they saved.</summary>
    [Theory]
    [InlineData("address", "pending", "saved.additionalHosts", "saved.cookieDomain", "saved.frameAncestors", "saved.publicUrl", "saved.trustedProxyNetworks")]
    [InlineData("backups", "interval")]
    [InlineData("backups.schedule", "lastRun")]
    [InlineData("certificates", "defaultId")]
    [InlineData("cleanup.clock", "looked", "waitingSince", "countFrom")]
    [InlineData("gate", "appDomain", "wildcard")]
    [InlineData("health.credentialReminders", "reminded")]
    [InlineData("https", "address", "localAddress", "tunnels")]
    [InlineData("invites", "defaultGroupId")]
    [InlineData("logbook", "homeportId")]
    [InlineData("overview", "hidden")]
    [InlineData("ldap", "groups.defaultGroupId")]
    [InlineData("oidc", "defaultGroupId")]
    [InlineData("oidc.generic", "connectionChanged")]
    [InlineData("signin.background", "file")]
    [InlineData("signin.selfservice", "registrationGroupId")]
    [InlineData("shipDirectory", "issuer")]
    [InlineData("shipDirectoryRoles", "issuer")]
    [InlineData("shipDirectoryState", "cursor", "cursorAt", "issuer", "snapshotAt")]
    public void A_null_an_earlier_version_saved_can_be_read(string section, params string[] fields)
    {
        // Not every section is one of the …Settings classes a restore looks at.
        var types = typeof(SettingsCheck).Assembly.GetTypes().Concat(typeof(SettingsStore).Assembly.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.GetField("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is { IsLiteral: true } f && f.GetRawConstantValue() as string == section)
            .Union(SettingsCheck.TypesOf(section)).ToList();
        Assert.NotEmpty(types);
        foreach (var type in types)
        {
            var stored = Defaults(type);
            foreach (var path in fields.Select(f => f.Split('.')))
            {
                var at = stored;
                foreach (var name in path[..^1])
                {
                    at = at[name]!.AsObject();
                }

                // The name is the one that's really saved.
                Assert.True(at.ContainsKey(path[^1]), $"{type.Name}: {string.Join('.', path)}");
                at[path[^1]] = null;
            }

            Assert.True(SettingsCheck.CanBeRead(section, stored.ToJsonString()), stored.ToJsonString());
            Assert.False(SettingsStore.IsDamaged(stored.ToJsonString(), type));
            Assert.NotNull(SettingsStore.Deserialize(stored.ToJsonString(), type));
        }
    }

    /// <summary>No version ever saved a text of a homepage widget or an app's sign-on as null, so there it can't be read.</summary>
    [Fact]
    public void A_null_text_of_a_widget_or_an_apps_sign_on_cant_be_read()
    {
        var wrong = new List<string>();
        foreach (var (section, type) in Sections().Where(s => s.Section.StartsWith("homepage.", StringComparison.Ordinal) || s.Section.StartsWith("sso.", StringComparison.Ordinal)))
        {
            foreach (var text in type.GetProperties().Where(p => p.PropertyType == typeof(string) && new NullabilityInfoContext().Create(p).WriteState == NullabilityState.NotNull))
            {
                var stored = Defaults(type);
                var name = JsonNamingPolicy.CamelCase.ConvertName(text.Name);
                if (stored.ContainsKey(name))
                {
                    stored[name] = null;
                    if (SettingsCheck.CanBeRead(section, stored.ToJsonString()))
                    {
                        wrong.Add($"{section}.{name}");
                    }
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

    private async Task<ReadableWhenDamaged> LeftAsync(string section, Type type, string json)
    {
        await ToRepairAsync(section, type, json);
        return await ReadAsync(nameof(SettingsStore.GetToRepairAsync), section, type);
    }

    private Task<ReadableWhenDamaged> StandInAsync(string section, Type type) => ReadAsync(nameof(SettingsStore.GetAsync), section, type);

    private Task<ReadableWhenDamaged> ReadAsync(string method, string section, Type type) => _fixture.WithScopeAsync(async services =>
    {
        var task = (Task)typeof(SettingsStore).GetMethod(method)!.MakeGenericMethod(type).Invoke(services.GetRequiredService<SettingsStore>(), [section, Ct])!;
        await task;
        return (ReadableWhenDamaged)task.GetType().GetProperty("Result")!.GetValue(task)!;
    });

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
