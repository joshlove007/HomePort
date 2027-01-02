using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations.Netdata;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Plugins.HealthChecks;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>
/// The checked changes of one <c>PUT /api/v2/config</c>, sorted by where each key goes (see <see cref="ConfigUpdate"/>).
/// <see cref="Add"/> refuses a value before anything is written; <see cref="ApplyAsync"/> writes them all.
/// </summary>
internal sealed class ConfigPlan
{
    private readonly List<(SettingRule Rule, JsonNode? Value)> _settings = [];
    private readonly List<(string Key, string Name, string Value)> _secrets = [];
    private readonly Dictionary<WidgetRule, WidgetChange> _widgets = [];
    private readonly Dictionary<string, JsonNode?> _unmapped = new(StringComparer.Ordinal);
    private string? _authBackend;
    private string? _ldapType;
    private string? _uuid;

    /// <summary>
    /// The keys whose value <see cref="ApplyAsync"/> actually changed, for the audit log. A key sent back as it reads
    /// (a secret masked, a setting at its current value) changes nothing and isn't written at all.
    /// </summary>
    public List<string> Changed { get; } = [];

    /// <summary>What went off with a single sign-on provider's new address, tenant or client, for the audit log.</summary>
    public List<string> Forgotten { get; } = [];

    public AdminError? Add(string key, JsonNode? value)
    {
        if (key.Length is 0 or > ConfigUpdate.MaxKeyLength || key.Any(char.IsControl))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "A config key is empty, too long or has control characters");
        }

        if (key == ConfigUpdate.HashKey)
        {
            return SecretStore.IsMasked(ConfigUpdate.Text(value))
                ? null
                : new AdminError(StatusCodes.Status422UnprocessableEntity, $"{key} can't be changed");
        }

        if (key == ConfigUpdate.UuidKey)
        {
            // Accepted only unchanged (checked against the stored one in ApplyAsync), so a saved-back config works.
            _uuid = ConfigUpdate.Text(value);
            return null;
        }

        if (SettingsMap.FindSecret(key) is { } secret)
        {
            return AddSecret(key, secret.Name, value);
        }

        if (SettingsMap.FindSetting(key) is { } rule)
        {
            return AddSetting(rule, value);
        }

        if (key == SettingsMap.AuthBackendKey)
        {
            _authBackend = ConfigUpdate.Text(value).Trim();
            return null;
        }

        if (key == SettingsMap.LdapTypeKey)
        {
            _ldapType = ConfigUpdate.Text(value).Trim();
            return SettingsMap.DirectoryTypes.Any(t => t.LdapType == _ldapType) ? null : AdminError.Invalid(key);
        }

        if (SettingsMap.FindWidget(key) is { } widget)
        {
            return AddWidget(widget, key, value);
        }

        // Bag or secret store is decided in ApplyAsync: a key already kept as a secret stays one.
        if (!SecretStore.IsMasked(ConfigUpdate.Text(value)))
        {
            _unmapped[key] = value?.DeepClone();
        }

        return null;
    }

    private AdminError? AddSecret(string key, string name, JsonNode? value)
    {
        var text = SecretStore.Cleaned(name, ConfigUpdate.Text(value));
        if (SecretStore.IsMasked(text))
        {
            return null;
        }

        // The API key works only at exactly that length (CompatKeys), so anything else would quietly lock scripts out.
        if (key == ConfigUpdate.ApiKeyKey && text.Length > 0 && (text.Length != CompatKeys.ApiKeyLength || !text.All(char.IsAsciiLetterOrDigit)))
        {
            return AdminError.Invalid(key);
        }

        _secrets.Add((key, name, text));
        return null;
    }

    private AdminError? AddSetting(SettingRule rule, JsonNode? value)
    {
        // A nullable number sent empty means "not set" (null), which isn't the same as its default.
        if (TypedDefaults.IsNullableNumber(rule.Section, rule.Property) && ConfigUpdate.Text(value).Trim().Length == 0)
        {
            _settings.Add((rule, null));
            return null;
        }

        if (Normalise(rule, value) is not { } setting)
        {
            return AdminError.Invalid(rule.Key);
        }

        // Any other word, or none, would leave it open who may sign in.
        if (rule is { Section: SettingsMap.LdapSection, Property: "mode" } && ConfigUpdate.Text(setting) is not (LdapSettings.Internal or LdapSettings.Both or LdapSettings.External))
        {
            return AdminError.Invalid(rule.Key);
        }

        _settings.Add((rule, setting));
        return null;
    }

    /// <summary>
    /// A config value as <paramref name="rule"/>'s setting stores it: converted, group mapping ids as numbers, an expiry
    /// as <c>YYYY-MM-DD</c>. Null when it isn't valid.
    /// </summary>
    private static JsonNode? Normalise(SettingRule rule, JsonNode? value)
    {
        var setting = SettingsMap.ToSetting(rule, ConfigUpdate.Raw(rule, value), out var valid);
        if (!valid || (rule.Property == "groupMappings" && setting is JsonObject mappings && !GroupMappings(mappings)))
        {
            return null;
        }

        if (rule.Property == "clientSecretExpires")
        {
            return ExpiryDate(setting.GetValue<string>()) is { } expires ? expires : null;
        }

        return setting;
    }

    /// <summary>
    /// Whether <paramref name="value"/> (normalised, null for "not set") is what <paramref name="rule"/> reads now. Both
    /// sides go through <see cref="Normalise"/>, so an imported <c>{"family":"4"}</c> equals <c>{"family":4}</c> and the
    /// stored form is kept.
    /// </summary>
    private static bool IsCurrent(SettingRule rule, JsonObject section, JsonNode? value)
    {
        var current = ConfigView.ConfigValue(rule, section);
        var currentUnset = TypedDefaults.IsNullableNumber(rule.Section, rule.Property) && SettingsMap.Scalar(current) is string { Length: 0 };
        if (value is null || currentUnset)
        {
            return value is null && currentUnset;
        }

        return current is not null && Normalise(rule, current) is { } normalised &&
               Same(SettingsMap.ToConfigValue(rule, normalised), SettingsMap.ToConfigValue(rule, value));
    }

    private AdminError? AddWidget(WidgetRule widget, string key, JsonNode? value)
    {
        if (!_widgets.TryGetValue(widget, out var change))
        {
            _widgets[widget] = change = new WidgetChange();
        }

        change.Keys.Add(key);
        if (key == widget.EnabledKey)
        {
            var flag = SettingsMap.ToSetting(new SettingRule(string.Empty, string.Empty, key, ValueKind.Flag, false), ConfigUpdate.Raw(value), out var valid);
            change.Enabled = flag.GetValue<bool>();
            return valid ? null : AdminError.Invalid(key);
        }

        if (!int.TryParse(ConfigUpdate.Text(value).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            return AdminError.Invalid(key);
        }

        if (key == widget.GroupKey)
        {
            change.GroupId = number;
            return number is >= GroupLevels.Admin and <= GroupLevels.Max ? null : AdminError.Invalid(key);
        }

        // HomePort keeps one position per widget: the lowest of its order keys, as the importer takes it.
        change.Order = Math.Min(change.Order ?? int.MaxValue, number);
        return null;
    }

    /// <summary>Group mappings map an identity provider's group to a HomePort group id, which the sign-in code reads as a number.</summary>
    private static bool GroupMappings(JsonObject mappings)
    {
        foreach (var (name, id) in mappings.ToList())
        {
            if (!int.TryParse(ConfigUpdate.Text(id).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var group) ||
                group is < GroupLevels.Admin or > GroupLevels.Max)
            {
                return false;
            }

            mappings[name] = group;
        }

        return true;
    }

    /// <summary>A client secret's expiry as the OIDC settings keep it (<c>YYYY-MM-DD</c>, or empty); null when it isn't a date.</summary>
    private static string? ExpiryDate(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return text;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>Organizr's normalisation for keys it doesn't know (docs/spec/api/settings.md, PUT steps 1 and 3).</summary>
    private static JsonNode Unmapped(string key, JsonNode? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        if (SettingsMap.Scalar(value) is string text)
        {
            switch (text)
            {
                case "true":
                    return true;
                case "false":
                    return false;
            }

            if (key is "logLocation" or "dbLocation" && text.Length > 0)
            {
                var path = text.Replace('\\', '/');
                path = path.EndsWith('/') ? path : path + "/";
                var drive = path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
                return drive || path.StartsWith('/') ? path : "/" + path;
            }
        }

        return value.DeepClone();
    }

    /// <summary>
    /// Writes the planned changes that differ from what HomePort runs with now (inside the caller's transaction), so a
    /// row is only rewritten when its value really changes. A secret that's sent, not masked, always is. Returns an error when the uuid was changed.
    /// </summary>
    public async Task<AdminError?> ApplyAsync(HomePortDb db, SecretStore secrets, DateTime now, CancellationToken cancellationToken)
    {
        var rows = await db.Settings.ToDictionaryAsync(row => row.Name, StringComparer.Ordinal, cancellationToken);
        var sections = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        JsonObject Section(string name) => sections.TryGetValue(name, out var section)
            ? section
            : sections[name] = rows.TryGetValue(name, out var row) ? ConfigView.Parse(row.Json) : [];

        if (_uuid is not null && _uuid != (SettingsMap.Scalar(Section(CompatSettings.Section)["uuid"]) as string ?? string.Empty))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"{ConfigUpdate.UuidKey} can't be changed");
        }

        // It's JSON, and what else is in it must not go: a backup or an edit by hand puts it right.
        bool Broken(string name)
        {
            try
            {
                using var document = JsonDocument.Parse(rows.TryGetValue(name, out var row) ? row.Json : "{}");
                return Backups.SettingsCheck.HasBrokenText(document.RootElement);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        bool Unreadable(string name) => rows.TryGetValue(name, out var row) && !Backups.SettingsCheck.CanBeRead(name, row.Json);

        // In a section that may be repaired by key: whether one of the fields that can't be read is among these, or none can.
        bool AnyLost(string name, Func<IReadOnlySet<string>, bool> among) => Unreadable(name) && !Backups.SettingsCheck.NeedsItsPage(name) &&
            (Backups.SettingsCheck.LostFields(name, rows[name].Json) is not { } lost || among(lost));

        // Where a secret went can't be told from such a field.
        bool Lost(CredentialBindings.Binding binding) => AnyLost(binding.Section, lost => CredentialBindings.DependsOn(binding, lost));

        if (await CheckCredentialBindingsAsync(db, Section, Lost, cancellationToken) is { } rebind)
        {
            return rebind;
        }

        var oldIssuer = Issuer(Section(SettingsMap.LdapSection));
        var touched = new HashSet<string>(StringComparer.Ordinal);
        JsonObject Change(string name)
        {
            touched.Add(name);
            return Section(name);
        }

        void Set(string section, string property, JsonNode value)
        {
            if (!Same(Section(section)[property], value))
            {
                Change(section)[property] = value;
            }
        }

        List<int>? groupIds = null;
        foreach (var (rule, value) in _settings)
        {
            // One that can't be read has no value yet, whatever it's shown as.
            if (!IsCurrent(rule, Section(rule.Section), value) || AnyLost(rule.Section, lost => lost.Contains(rule.Property)))
            {
                // Netdata's custom charts become queries, so a changed value must be charts HomePort can query. Checked
                // only when it changes, so an imported value HomePort doesn't understand can still be saved back.
                if (rule.Key == "netdataCustom" && !NetdataMetrics.AllValid(value as JsonObject))
                {
                    return AdminError.Invalid(rule.Key);
                }

                // The HealthChecks plugin's services are requested and pinged, so a changed list must be one it can run.
                if (rule.Key == HealthCheckItem.ConfigKey && !HealthCheckItem.TryParseStrict(value?.GetValue<string>(), out _))
                {
                    return AdminError.Invalid(rule.Key);
                }

                // A plugin's "who may" group must be one its admin page would accept.
                if (Plugins.PluginGroups.ForConfigKey(rule.Key) is { } allowed)
                {
                    groupIds ??= await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken);
                    if (SettingsMap.Scalar(value) is not long group || group is < int.MinValue or > int.MaxValue || !allowed((int)group, groupIds))
                    {
                        return AdminError.Invalid(rule.Key);
                    }
                }

                Change(rule.Section)[rule.Property] = value;
                Changed.Add(rule.Key);
            }
        }

        if (_authBackend is { } backend && backend != ConfigView.AuthBackend(Section(SettingsMap.LdapSection), Section(SettingsMap.UnmappedSection)))
        {
            Set(SettingsMap.LdapSection, "enabled", backend == "ldap");
            if (backend is "ldap" or "")
            {
                if (Section(SettingsMap.UnmappedSection).ContainsKey(SettingsMap.AuthBackendKey))
                {
                    Change(SettingsMap.UnmappedSection).Remove(SettingsMap.AuthBackendKey);
                }
            }
            else
            {
                // Another backend (Plex, Jellyfin, ...) isn't supported; kept like the importer keeps it.
                Change(SettingsMap.UnmappedSection)[SettingsMap.AuthBackendKey] = backend;
            }

            Changed.Add(SettingsMap.AuthBackendKey);
        }

        if (_ldapType is not null && _ldapType != ConfigView.LdapType(Section(SettingsMap.LdapSection)))
        {
            Set(SettingsMap.LdapSection, "directoryType", SettingsMap.DirectoryTypeFor(_ldapType));
            Changed.Add(SettingsMap.LdapTypeKey);
        }

        // An import can leave the mode empty, or as Organizr had it, while the directory is off. Switched on, it checks nothing until somebody chooses.
        if (touched.Contains(SettingsMap.LdapSection) && Section(SettingsMap.LdapSection) is var directory && SettingsMap.Scalar(directory["enabled"]) is true &&
            SettingsMap.Scalar(directory["mode"]) is string and not (LdapSettings.Internal or LdapSettings.Both or LdapSettings.External))
        {
            Set(SettingsMap.LdapSection, "mode", LdapSettings.Internal);
        }

        var secretNames = _secrets.Select(s => s.Name).Concat(_unmapped.Keys.Select(SettingsMap.UnmappedSecretName)).ToList();
        var storedSecrets = (await db.Secrets.Where(s => secretNames.Contains(s.Name)).Select(s => s.Name).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var secretChanges = _secrets.ToList();

        // An unknown key goes to the secret store when its name or anything inside it looks secret, or when it's kept
        // there already (so a saved-back ***Secure*** never lands in the bag); never in both places.
        foreach (var (key, value) in _unmapped)
        {
            var name = SettingsMap.UnmappedSecretName(key);
            var bag = Section(SettingsMap.UnmappedSection);
            if (SettingsMap.IsSecretKey(key) || SettingsMap.ContainsSecret(value) || storedSecrets.Contains(name))
            {
                secretChanges.Add((key, name, ConfigUpdate.Text(value)));
                if (bag.ContainsKey(key))
                {
                    Change(SettingsMap.UnmappedSection).Remove(key);
                    Changed.Add(key);
                }
            }
            else if (bag.TryGetPropertyValue(key, out var existing) && JsonNode.DeepEquals(existing, value))
            {
                // Sent back exactly as stored (an imported "true" or "data\\db" included): nothing to normalise or write.
            }
            else if (Unmapped(key, value) is var normalised && !Same(ConfigView.Unmapped(key, bag), normalised))
            {
                Change(SettingsMap.UnmappedSection)[key] = normalised;
                Changed.Add(key);
            }
        }

        // A few keys written over sign-in settings that can't be read would pass for all of them, so their page saves them whole.
        // Any other section may be repaired by key, when all of it can be read afterwards. A secret belongs to the rest of its
        // section. Clearing one that isn't there is no change.
        var written = secretChanges.Where(s => s.Value.Length > 0 || storedSecrets.Contains(s.Name)).Select(s => SettingsMap.SectionOfSecret(s.Name));
        if (touched.Concat(written).Any(name => Unreadable(name) &&
            (Broken(name) || Backups.SettingsCheck.NeedsItsPage(name) || !touched.Contains(name) || !Backups.SettingsCheck.CanBeRead(name, sections[name].ToJsonString()))))
        {
            return AdminWrite.Damaged;
        }

        foreach (var name in touched)
        {
            // As on the provider's page; before the check that an Admin can still get in, which has to see the result.
            var before = rows.TryGetValue(name, out var stored) ? ConfigView.Parse(stored.Json) : [];
            if (OidcAdminRights.ForgetTrust(name, before, sections[name], await ProviderConnection.ChangedAtAsync(db, name, now, cancellationToken)) is { Count: > 0 } off)
            {
                Forgotten.Add($"{name}: {OidcAdminRights.Listed(off)}");
            }

            var json = sections[name].ToJsonString();
            if (rows.TryGetValue(name, out var row))
            {
                row.Json = json;
                row.Updated = now;
            }
            else
            {
                db.Settings.Add(new SettingsSection { Name = name, Json = json, Updated = now });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var (key, name, value) in secretChanges)
        {
            // Clearing a secret that isn't there changes nothing, and neither does the mask. Any other value is a change,
            // whatever is stored now.
            if (value.Length > 0 || storedSecrets.Contains(name))
            {
                await secrets.ApplyAsync(name, value, cancellationToken);
                Changed.Add(key);
            }
        }

        await ApplyWidgetsAsync(db, cancellationToken);
        if (touched.Contains(SettingsMap.LdapSection))
        {
            // As on the sign-in settings page: an Admin pointing HomePort at the directory under a new address moves its links.
            await DirectoryLinks.MoveToIssuerAsync(db, oldIssuer, Issuer(Section(SettingsMap.LdapSection)), now, cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// Refuses a change that would send a stored credential to another URL or with a weaker certificate check unless the
    /// credential is sent again (or cleared) in the same request (<see cref="CredentialBindings"/>). Applies to everyone.
    /// </summary>
    /// <param name="lost">Whether nobody can tell any more where a binding's secrets went: then they're only kept without an address.</param>
    private async Task<AdminError?> CheckCredentialBindingsAsync(
        HomePortDb db, Func<string, JsonObject> section, Func<CredentialBindings.Binding, bool> lost, CancellationToken cancellationToken)
    {
        var resent = _secrets.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var binding in CredentialBindings.All)
        {
            var planned = _settings.Where(s => s.Rule.Section == binding.Section).ToDictionary(s => s.Rule.Property, s => s.Value, StringComparer.Ordinal);
            if (planned.Count == 0)
            {
                continue;
            }

            JsonNode? Before(string property) =>
                Array.Find(SettingsMap.Settings, rule => rule.Section == binding.Section && rule.Property == property) is { } rule
                    ? ConfigView.ConfigValue(rule, section(binding.Section))
                    : null;
            JsonNode? After(string property) => planned.TryGetValue(property, out var value) ? value : Before(property);
            if (!CredentialBindings.NeedsSecretsAgain(binding, lost(binding) ? null : Before, After))
            {
                continue;
            }

            foreach (var file in binding.Files)
            {
                if (SettingsMap.Scalar(section(binding.Section)[file]) is string reference && reference.Trim().Length > 0)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, CredentialBindings.FileMessage(binding.Section, file));
                }
            }

            foreach (var name in binding.Secrets.Where(name => !resent.Contains(name)))
            {
                if (await db.Secrets.AnyAsync(s => s.Name == name, cancellationToken))
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, CredentialBindings.Message(CredentialBindings.KeyOf(name)));
                }
            }
        }

        return null;
    }

    private static bool Same(JsonNode? a, JsonNode? b) => a is not null && b is not null && a.ToJsonString() == b.ToJsonString();

    private async Task ApplyWidgetsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        if (_widgets.Count == 0)
        {
            return;
        }

        // The same row ConfigView reads and the homepage shows: first by order, then id.
        var items = await db.HomepageItems.OrderBy(i => i.Order).ThenBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var (widget, change) in _widgets)
        {
            var defaultOrder = widget.DefaultOrder;
            var item = items.Find(i => i.Type == widget.Type);
            // Without a row a widget reads as off, its default group and its default position (ConfigView).
            var enabled = change.Enabled ?? item?.Enabled ?? false;
            var groupId = change.GroupId ?? item?.RequiredGroupId ?? widget.DefaultGroupId;
            var order = change.Order ?? item?.Order ?? defaultOrder;
            if ((item?.Enabled ?? false) == enabled && (item?.RequiredGroupId ?? widget.DefaultGroupId) == groupId && (item?.Order ?? defaultOrder) == order)
            {
                continue;
            }

            var reordered = item is not null && item.Order != order;
            if (item is null)
            {
                item = new HomepageItem { Type = widget.Type };
                db.HomepageItems.Add(item);
                items.Add(item);
            }

            (item.Enabled, item.RequiredGroupId, item.Order) = (enabled, groupId, order);
            if (reordered)
            {
                RemoveLeftovers(db, items, item);
            }

            Changed.AddRange(change.Keys);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Other rows for <paramref name="item"/>'s widget are leftovers the homepage ignores. A new order could put one of
    /// them first and make it the row that counts, so a reorder removes them and the row just written is the only one.
    /// </summary>
    private static void RemoveLeftovers(HomePortDb db, List<HomepageItem> items, HomepageItem item)
    {
        foreach (var other in items.Where(i => i.Type == item.Type && !ReferenceEquals(i, item)).ToList())
        {
            db.HomepageItems.Remove(other);
            items.Remove(other);
        }
    }

    private static string Issuer(JsonObject ldap) =>
        PasswordSignIn.DirectoryIssuer((SettingsStore.IsDamaged(ldap.ToJsonString(), typeof(LdapSettings)) ? null : ldap.Deserialize<LdapSettings>(JsonSerializerOptions.Web)) ?? new LdapSettings());

    private sealed class WidgetChange
    {
        public bool? Enabled { get; set; }

        public int? GroupId { get; set; }

        public int? Order { get; set; }

        public List<string> Keys { get; } = [];
    }
}
