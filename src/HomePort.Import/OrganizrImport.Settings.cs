using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// config.php: homepage widgets, settings sections, secrets and the unmapped bag.
public sealed partial class OrganizrImport
{
    /// <summary>Report rows for the homepage widgets, on and off after the import.</summary>
    public const string EnabledWidgets = "Homepage widgets (on)";

    public const string DisabledWidgets = "Homepage widgets (off)";

    private async Task ImportWidgetsAsync(Run run, CancellationToken cancellationToken)
    {
        // Split by whether the widget is on after the import, so the admin sees how many will show.
        var enabledCount = run.Report.Count(EnabledWidgets);
        var disabledCount = run.Report.Count(DisabledWidgets);
        var items = await db.HomepageItems.ToListAsync(cancellationToken);
        foreach (var widget in SettingsMap.Widgets)
        {
            // Organizr leaves out keys that equal their default (off, group 1 or the widget's own), so a missing key means exactly that.
            var configured = run.Config.Has(widget.EnabledKey);
            var enabled = Loose.Bool(run.Config.Take(widget.EnabledKey)) ?? false;
            var groupId = Loose.Int(run.Config.Take(widget.GroupKey)) ?? widget.DefaultGroupId;
            var item = items.Find(i => i.Type == widget.Type);
            // A widget without an order key keeps its place; a new one goes to its default position.
            var order = widget.OrderKeys.Length == 0
                ? item?.Order ?? widget.DefaultOrder
                : widget.OrderKeys.Min(key => Loose.Int(run.Config.Take(key.Key)) ?? key.Default);
            if (!configured && item is null)
            {
                continue;
            }

            var count = enabled ? enabledCount : disabledCount;
            count.Read++;
            run.Report.Mappings.Add(new($"{widget.EnabledKey}, {widget.GroupKey}, {string.Join(", ", widget.OrderKeys.Select(k => k.Key))}", $"homepage widget '{widget.Type}'"));
            if (item is null)
            {
                item = new HomepageItem { Type = widget.Type };
                db.HomepageItems.Add(item);
                items.Add(item);
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

            if (db.Entry(item).State != EntityState.Added && (item.Enabled, item.Order, item.RequiredGroupId) != (enabled, order, groupId))
            {
                run.ReplacedCards.Add(item.Enabled == enabled ? widget.Type : $"{widget.Type} ({(enabled ? "on" : "off")} now)");
            }

            item.Enabled = enabled;
            item.Order = order;
            item.RequiredGroupId = groupId;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ImportSettingsAsync(Run run, CancellationToken cancellationToken)
    {
        var sections = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var rule in SettingsMap.Settings)
        {
            var present = run.Config.Has(rule.Key);
            var raw = run.Config.Take(rule.Key);
            if (!present && rule.Default is null)
            {
                continue;
            }

            if (!sections.TryGetValue(rule.Section, out var section))
            {
                sections[rule.Section] = section = [];
            }

            // A text setting given as a PHP array (HEALTHCHECKS-all-items) is kept as its JSON.
            if (raw is OrderedDictionary<string, object?> nested && rule.Kind is ValueKind.Text or ValueKind.JsonText)
            {
                raw = ToJson(nested)!.ToJsonString();
            }

            section[rule.Property] = ToSetting(rule, present ? raw : rule.Default, run.Report);
            if (present)
            {
                run.Report.Mappings.Add(new(rule.Key, $"settings {rule.Section}.{rule.Property}"));
            }
        }

        foreach (var row in await db.Settings.AsNoTracking().Select(s => new { s.Name, s.Json }).ToListAsync(cancellationToken))
        {
            if (!canRead(row.Name, row.Json))
            {
                run.Unreadable.Add(row.Name);
            }
        }

        MapLdapBackend(run, sections["ldap"]);
        MapSelfService(run, sections);
        if (SettingsMap.MapRTorrentEndpoint(sections["homepage.rtorrent"]) is { } rtorrentNote)
        {
            run.Report.Warn(rtorrentNote);
        }
        await MapMailAsync(run, sections, cancellationToken);
        await KeepSignInMethodsAsync(run, sections, cancellationToken);
        LeaveUnreadable(run, sections);
        WarnAboutWeakSettings(run, sections);
        ReportIgnoredSettings(run);

        var count = run.Report.Count("Settings sections");
        // Skipped secrets stay as stored, so a changed address must not take them along (KeepCredentialAddresses); in a
        // full import Organizr's secrets replace them, and only credentials read from files stay.
        IReadOnlySet<string> storedSecrets = run.Options.SkipSecrets
            ? await db.Secrets.Select(s => s.Name).ToHashSetAsync(StringComparer.Ordinal, cancellationToken)
            : new HashSet<string>();
        var holdBack = await holdBackMappings(run.Options, cancellationToken);
        foreach (var (name, values) in sections)
        {
            count.Read++;
            if (await MergeSectionAsync(run, name, values, storedSecrets, cancellationToken))
            {
                count.Created++;
            }
            else
            {
                count.Updated++;
            }
        }

        // Once all of them are written: a provider without mappings of its own goes by the shared ones.
        foreach (var note in await holdBack(cancellationToken))
        {
            run.Report.Warn(note);
        }
    }

    /// <summary>
    /// Settings HomePort can't read stay exactly as they're stored, and so do their secrets: written over, what an Admin had made
    /// stricter than Organizr would be gone.
    /// </summary>
    private static void LeaveUnreadable(Run run, Dictionary<string, JsonObject> sections)
    {
        foreach (var name in run.Unreadable.Where(sections.ContainsKey).Order(StringComparer.Ordinal).ToList())
        {
            sections.Remove(name);
            run.HeldSecrets.UnionWith(SettingsMap.Secrets.Select(rule => rule.Name).Where(secret => SettingsMap.SectionOfSecret(secret) == name));
            WarnUnreadable(run, name);
            // Nobody knows which directory it is, so nobody the import brings over is linked to it.
            run.KeptOtherDirectory |= name == SettingsMap.LdapSection;
        }
    }

    private static void WarnUnreadable(Run run, string section)
    {
        if (run.UnreadableNamed.Add(section))
        {
            run.Report.Warn($"{section}: not imported. HomePort can't read the settings saved for it, so they stay as they are. Repair them on their page or restore a backup, and import again.");
        }
    }

    /// <summary>The settings HomePort can't read that nothing above has named: the import has nothing for them, and leaves them too.</summary>
    private static void ReportUnreadable(Run run)
    {
        foreach (var name in run.Unreadable.Where(run.UnreadableNamed.Add).Order(StringComparer.Ordinal).ToList())
        {
            run.Report.Warn(name switch
            {
                DockSection => $"{name}: HomePort can't read which tabs are docked, so this stays as it is and no tab that was already there was changed. Repair it or restore a backup, and import again.",
                _ => $"{name}: HomePort can't read what's saved there. The import changes nothing there, so it stays as it is. Repair it on its page or restore a backup.",
            });
        }
    }

    private static void MapLdapBackend(Run run, JsonObject ldap)
    {
        var authType = Loose.Text(run.Config.Values.GetValueOrDefault("authType")) ?? "internal";
        var backend = Loose.Text(run.Config.Values.GetValueOrDefault("authBackend")) ?? string.Empty;
        if (backend is "" or "ldap")
        {
            run.Config.Take("authBackend");
        }
        else if (authType != "internal")
        {
            // Left in the unmapped bag.
            run.Report.Warn($"Organizr signs people in through '{backend}', which HomePort doesn't support yet; only local accounts work after the import.");
        }

        ldap["enabled"] = backend == "ldap" && authType is "both" or "external";
        ldap["directoryType"] = SettingsMap.DirectoryTypeFor(Loose.Text(run.Config.Take(SettingsMap.LdapTypeKey)));
    }

    private static JsonNode ToSetting(SettingRule rule, object? value, ImportReport report)
    {
        var setting = SettingsMap.ToSetting(rule, value, out var valid);
        if (!valid)
        {
            report.Warn(rule.Kind switch
            {
                ValueKind.Flag => $"{rule.Key} isn't true or false; Organizr's default is used.",
                ValueKind.Number => $"{rule.Key} isn't a whole number; Organizr's default is used.",
                ValueKind.JsonText => $"{rule.Key} isn't a JSON list, so it was imported empty; add the services again.",
                _ => $"{rule.Key} isn't a JSON object, so it was imported empty; set the group mappings again.",
            });
        }

        return setting;
    }

    /// <summary>Settings Organizr ran with that are weaker than what HomePort would choose.</summary>
    private static void WarnAboutWeakSettings(Run run, Dictionary<string, JsonObject> sections)
    {
        foreach (var (name, section) in sections)
        {
            if (section["disableCertCheck"]?.GetValue<bool>() == true && !string.IsNullOrEmpty(section["url"]?.GetValue<string>()))
            {
                run.Report.Warn($"{name}: TLS certificate checks are off, as they were in Organizr. Turn them on or trust the certificate instead.");
            }
        }

        if (sections.TryGetValue("signin", out var signin) && signin["rememberMeDays"]!.GetValue<int>() > 30)
        {
            run.Report.Warn($"signin: \"remember me\" keeps people signed in for {signin["rememberMeDays"]} days; HomePort suggests 30 at most.");
        }

        if (signin is not null && signin["maxLoginAttempts"]!.GetValue<int>() is <= 0 or > 10)
        {
            run.Report.Warn($"signin: {signin["maxLoginAttempts"]} failed sign-ins are allowed before a lockout; HomePort suggests 5.");
        }

        if (sections.TryGetValue("oidc", out var oidc) && oidc["linkExistingUsers"]!.GetValue<bool>())
        {
            run.Report.Info("oidc: HomePort links an SSO sign-in to an existing account by email only the first time, and never automatically for admins.");
        }

        if (sections.TryGetValue("oidc.entra", out var entra) && entra["enabled"]!.GetValue<bool>() &&
            DateTime.TryParse(entra["clientSecretExpires"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires) &&
            expires < run.Now.AddDays(30))
        {
            run.Report.Warn($"oidc.entra: the client secret expires on {expires:yyyy-MM-dd}. HomePort can use a certificate credential instead.");
        }
    }

    /// <summary>
    /// Sets the imported properties on a settings section, keeping any others already there. An address or TLS option a
    /// credential HomePort keeps is bound to (one of <paramref name="storedSecrets"/>, or one read from a file) keeps its
    /// saved value, as <see cref="KeepCredentialAddresses"/> decides, and the report says so.
    /// </summary>
    /// <returns>True when the section didn't exist yet.</returns>
    private async Task<bool> MergeSectionAsync(Run run, string name, JsonObject values, IReadOnlySet<string> storedSecrets, CancellationToken cancellationToken)
    {
        var row = await db.Settings.FindAsync([name], cancellationToken);
        var saved = row is null ? [] : ParseObject(row.Json);
        var merged = (JsonObject)saved.DeepClone();
        foreach (var (property, value) in values)
        {
            merged[property] = value?.DeepClone();
        }

        var proposed = name == SettingsMap.LdapSection ? (JsonObject)merged.DeepClone() : null;
        foreach (var kept in keepCredentialAddresses(name, saved, merged, storedSecrets))
        {
            run.Report.Warn(kept.Note);
            run.HeldSecrets.UnionWith(kept.Secrets);
        }

        // After what's kept: with the saved address nothing has moved.
        if (forgetProviderTrust(name, saved, merged, await ProviderConnection.ChangedAtAsync(db, name, run.Now, cancellationToken)) is { } forgotten)
        {
            run.Report.Warn(forgotten);
        }

        WarnAboutLoopbackAddresses(run, name, values, merged);
        if (name == SettingsMap.LdapSection)
        {
            // What the directory will really be reached with, kept TLS options and servers included.
            WarnAboutLdapTls(run, merged);
        }

        // Only kept servers or base DN make it another directory than Organizr's; kept TLS options don't.
        if (proposed is not null && DirectoryKey(ParseDirectory(proposed)) != DirectoryKey(ParseDirectory(merged)))
        {
            run.KeptOtherDirectory = true;
        }

        var changed = values.Select(v => v.Key).Where(key => saved.ContainsKey(key) && !SameSetting(saved[key], merged[key])).ToList();
        if (changed.Count > 0 && name != "compat")
        {
            run.ReplacedSettings.Add($"{name} ({string.Join(", ", changed)})");
        }

        if (row is null)
        {
            db.Settings.Add(new SettingsSection { Name = name, Json = merged.ToJsonString(), Updated = run.Now });
        }
        else
        {
            row.Json = merged.ToJsonString();
            row.Updated = run.Now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return row is null;
    }

    private static bool SameSetting(JsonNode? a, JsonNode? b) =>
        JsonNode.DeepEquals(a, b) || (a?.ToJsonString() ?? "\"\"") == (b?.ToJsonString() ?? "\"\"");

    /// <summary>What was already set up here and isn't any more: settings aren't rows that can stand side by side.</summary>
    private static void ReportReplaced(Run run)
    {
        Report("Settings replaced with Organizr's: ", run.ReplacedSettings, "; ", ".");
        Report("Homepage cards changed to how Organizr has them (on or off, order, group): ", run.ReplacedCards, ", ", ".");
        Report("Stored passwords and keys replaced with Organizr's: ", run.ReplacedSecrets, ", ", ".");

        void Report(string before, List<string> items, string between, string after)
        {
            if (items.Count > 0)
            {
                run.Report.Warn(before + string.Join(between, items) + after);
            }
        }
    }

    private static JsonObject ParseObject(string json) => SettingsJson.ParseObject(json) ?? [];

    private async Task ImportSecretsAsync(Run run, CancellationToken cancellationToken)
    {
        foreach (var rule in SettingsMap.Secrets)
        {
            var value = run.Config.Text(rule.Key);
            if (run.HeldSecrets.Contains(rule.Name))
            {
                // HomePort's settings for it stay, so Organizr's credential (or its absence) belongs elsewhere or may be old.
                if (!run.Options.SkipSecrets && (string.IsNullOrEmpty(value) ? null : Reveal(run, rule.Key, value)) != await secrets.GetAsync(rule.Name, cancellationToken))
                {
                    run.Report.Warn($"{rule.Key} wasn't imported and secret {rule.Name} stays as it is: HomePort kept its own settings for it.");
                }
            }
            else if (!string.IsNullOrEmpty(value))
            {
                run.Report.Mappings.Add(new(rule.Key, $"secret {rule.Name}"));
                var revealed = Reveal(run, rule.Key, value);
                await StoreSecretAsync(run, rule.Name, revealed, cancellationToken);
                if (!run.Options.SkipSecrets)
                {
                    WarnAboutLoopbackSecret(run, rule, revealed);
                }
            }
            else
            {
                // Empty or left out (its default is empty): Organizr has no such credential any more, so neither does HomePort.
                await RemoveSecretAsync(run, rule.Name, cancellationToken);
            }
        }
    }

    /// <summary>Keeps every config key the importer didn't use; secrets among them go to the secret store, never into settings.</summary>
    private async Task ImportUnmappedAsync(Run run, CancellationToken cancellationToken)
    {
        if (run.Unreadable.Contains(UnmappedSection))
        {
            // Its secrets too: what they belong to is in there.
            WarnUnreadable(run, UnmappedSection);
            return;
        }

        var bag = new JsonObject();
        var stored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in run.Config.Values)
        {
            if (run.Config.IsUsed(key))
            {
                continue;
            }

            // A secret-looking key, or an array with one anywhere inside it, goes to the secret store as a whole.
            var nested = value as OrderedDictionary<string, object?>;
            if (OrganizrConfig.IsSecret(key) || (nested is not null && OrganizrConfig.ContainsSecret(nested)))
            {
                var secret = nested is null ? Loose.Text(value) : ToJson(nested)!.ToJsonString();
                if (string.IsNullOrEmpty(secret))
                {
                    continue;
                }

                if (run.Options.SkipSecrets)
                {
                    run.Report.Warn($"{key} holds secrets, so it was dropped (secrets aren't imported).");
                    continue;
                }

                var name = SettingsMap.UnmappedSecretName(key);
                stored.Add(name);
                run.Report.Mappings.Add(new(key, $"secret {name}"));
                await StoreSecretAsync(run, name, nested is null ? Reveal(run, key, secret) : secret, cancellationToken);
                continue;
            }

            bag[key] = ToJson(value);
            run.Report.UnmappedKeys.Add(key);
        }

        // An unmapped secret that is now empty or gone from config.php goes from HomePort too.
        var prefix = UnmappedSection + ".";
        foreach (var name in await db.Secrets.Where(s => s.Name.StartsWith(prefix)).Select(s => s.Name).ToListAsync(cancellationToken))
        {
            if (!stored.Contains(name))
            {
                await RemoveSecretAsync(run, name, cancellationToken);
            }
        }

        if (run.Report.UnusedSecrets.Count > 0)
        {
            run.Report.Info($"{run.Report.UnusedSecrets.Count} secret(s) for integrations HomePort doesn't use are kept anyway, so nothing is lost " +
                "(see \"Secrets kept but unused\"). An Admin can delete them under Admin > Import from Organizr.");
        }

        var row = await db.Settings.FindAsync([UnmappedSection], cancellationToken);
        if (row is null)
        {
            db.Settings.Add(new SettingsSection { Name = UnmappedSection, Json = bag.ToJsonString(), Updated = run.Now });
        }
        else
        {
            row.Json = bag.ToJsonString();
            row.Updated = run.Now;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Decrypts an <c>enc</c> value (data-model.md §3). One that won't decrypt was most likely never encrypted, so it's kept as written and flagged.</summary>
    private static string Reveal(Run run, string key, string value)
    {
        if (!OrganizrConfig.IsEncrypted(key))
        {
            return value;
        }

        if (OrganizrCrypto.TryDecrypt(run.OrganizrHash, value, out var plaintext))
        {
            return plaintext;
        }

        run.Report.Warn($"{key} couldn't be decrypted with organizrHash, so it was imported as written (probably never encrypted). Check that it works.");
        return value;
    }

    private async Task StoreSecretAsync(Run run, string name, string value, CancellationToken cancellationToken)
    {
        if (run.Options.SkipSecrets)
        {
            return;
        }

        // HomePort makes the compat ones up itself until an import brings Organizr's.
        if (!name.StartsWith("compat.", StringComparison.Ordinal) && await db.Secrets.AnyAsync(s => s.Name == name, cancellationToken) && await secrets.GetAsync(name, cancellationToken) != value)
        {
            run.ReplacedSecrets.Add(name);
        }

        await secrets.SetAsync(name, value, cancellationToken);
        run.Report.Secrets.Add(name);
        if (SecretsInUse.IsKeptButUnused(name))
        {
            run.Report.UnusedSecrets.Add(name);
        }
    }

    /// <summary>Removes a secret the source no longer has (kept when secrets are skipped, since nothing replaces it).</summary>
    private async Task RemoveSecretAsync(Run run, string name, CancellationToken cancellationToken)
    {
        if (run.Options.SkipSecrets || !await db.Secrets.AnyAsync(s => s.Name == name, cancellationToken))
        {
            return;
        }

        await secrets.RemoveAsync(name, cancellationToken);
        run.Report.Info($"Secret {name} was removed: Organizr doesn't have it any more.");
    }

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        bool flag => flag,
        long number => number,
        double number => number,
        OrderedDictionary<string, object?> map => new JsonObject(map.Select(entry => KeyValuePair.Create(entry.Key, ToJson(entry.Value)))),
        _ => Loose.Text(value),
    };
}
