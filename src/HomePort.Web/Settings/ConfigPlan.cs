using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>
/// The checked changes of one <c>PUT /api/v2/config</c>, sorted by where each key goes (see <see cref="ConfigUpdate"/>).
/// <see cref="Add"/> refuses a value before anything is written; <see cref="ApplyAsync"/> writes them all.
/// </summary>
internal sealed class ConfigPlan
{
    private readonly List<(SettingRule Rule, JsonNode Value)> _settings = [];
    private readonly List<(string Name, string Value)> _secrets = [];
    private readonly Dictionary<WidgetRule, WidgetChange> _widgets = [];
    private readonly Dictionary<string, JsonNode?> _unmapped = new(StringComparer.Ordinal);
    private string? _authBackend;
    private string? _ldapType;
    private string? _uuid;

    /// <summary>The keys that change something, for the audit log (secrets sent back masked don't).</summary>
    public List<string> Changed { get; } = [];

    public AdminError? Add(string key, JsonNode? value)
    {
        if (key.Length is 0 or > ConfigUpdate.MaxKeyLength || key.Any(char.IsControl))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "A config key is empty, too long or has control characters");
        }

        if (key == ConfigUpdate.HashKey)
        {
            return ConfigUpdate.Text(value) == SecretStore.Masked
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
            Changed.Add(key);
            return null;
        }

        if (key == SettingsMap.LdapTypeKey)
        {
            _ldapType = ConfigUpdate.Text(value).Trim();
            Changed.Add(key);
            return SettingsMap.DirectoryTypes.Any(t => t.LdapType == _ldapType) ? null : AdminError.Invalid(key);
        }

        if (SettingsMap.FindWidget(key) is { } widget)
        {
            return AddWidget(widget, key, value);
        }

        // Bag or secret store is decided in ApplyAsync: a key already kept as a secret stays one.
        if (ConfigUpdate.Text(value) != SecretStore.Masked)
        {
            _unmapped[key] = value?.DeepClone();
            Changed.Add(key);
        }

        return null;
    }

    private AdminError? AddSecret(string key, string name, JsonNode? value)
    {
        var text = ConfigUpdate.Text(value);
        if (text == SecretStore.Masked)
        {
            return null;
        }

        // The API key works only at exactly that length (CompatKeys), so anything else would quietly lock scripts out.
        if (key == ConfigUpdate.ApiKeyKey && text.Length > 0 && (text.Length != CompatKeys.ApiKeyLength || !text.All(char.IsAsciiLetterOrDigit)))
        {
            return AdminError.Invalid(key);
        }

        _secrets.Add((name, text));
        Changed.Add(key);
        return null;
    }

    private AdminError? AddSetting(SettingRule rule, JsonNode? value)
    {
        var setting = SettingsMap.ToSetting(rule, ConfigUpdate.Raw(value), out var valid);
        if (!valid || (setting is JsonObject mappings && !GroupMappings(mappings)))
        {
            return AdminError.Invalid(rule.Key);
        }

        if (rule.Property == "clientSecretExpires")
        {
            if (ExpiryDate(setting.GetValue<string>()) is not { } expires)
            {
                return AdminError.Invalid(rule.Key);
            }

            setting = expires;
        }

        _settings.Add((rule, setting));
        Changed.Add(rule.Key);
        return null;
    }

    private AdminError? AddWidget(WidgetRule widget, string key, JsonNode? value)
    {
        if (!_widgets.TryGetValue(widget, out var change))
        {
            _widgets[widget] = change = new WidgetChange();
        }

        Changed.Add(key);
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

    /// <summary>Writes the planned changes (inside the caller's transaction). Returns an error when the uuid was changed.</summary>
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

        var ldapChanged = _authBackend is not null || _ldapType is not null || _settings.Any(s => s.Rule.Section == SettingsMap.LdapSection);
        var oldIssuer = ldapChanged ? Issuer(Section(SettingsMap.LdapSection)) : null;
        var touched = new HashSet<string>(StringComparer.Ordinal);
        JsonObject Change(string name)
        {
            touched.Add(name);
            return Section(name);
        }

        foreach (var (rule, value) in _settings)
        {
            Change(rule.Section)[rule.Property] = value;
        }

        if (_authBackend is { } backend)
        {
            Change(SettingsMap.LdapSection)["enabled"] = backend == "ldap";
            var bag = Change(SettingsMap.UnmappedSection);
            if (backend is "ldap" or "")
            {
                bag.Remove(SettingsMap.AuthBackendKey);
            }
            else
            {
                // Another backend (Plex, Jellyfin, ...) isn't supported; kept like the importer keeps it.
                bag[SettingsMap.AuthBackendKey] = backend;
            }
        }

        if (_ldapType is not null)
        {
            Change(SettingsMap.LdapSection)["directoryType"] = SettingsMap.DirectoryTypeFor(_ldapType);
        }

        // An unknown key goes to the secret store when its name or anything inside it looks secret, or when it's kept
        // there already (so a saved-back ***Secure*** never lands in the bag); never in both places.
        var unmappedNames = _unmapped.Keys.Select(SettingsMap.UnmappedSecretName).ToList();
        var storedSecrets = (await db.Secrets.Where(s => unmappedNames.Contains(s.Name)).Select(s => s.Name).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var unmappedSecrets = new List<(string Name, string Value)>();
        foreach (var (key, value) in _unmapped)
        {
            var name = SettingsMap.UnmappedSecretName(key);
            if (SettingsMap.IsSecretKey(key) || SettingsMap.ContainsSecret(value) || storedSecrets.Contains(name))
            {
                unmappedSecrets.Add((name, ConfigUpdate.Text(value)));
                if (Section(SettingsMap.UnmappedSection).ContainsKey(key))
                {
                    Change(SettingsMap.UnmappedSection).Remove(key);
                }
            }
            else
            {
                Change(SettingsMap.UnmappedSection)[key] = Unmapped(key, value);
            }
        }

        foreach (var name in touched)
        {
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
        foreach (var (name, value) in _secrets.Concat(unmappedSecrets))
        {
            await secrets.ApplyAsync(name, value, cancellationToken);
        }

        await ApplyWidgetsAsync(db, cancellationToken);
        if (oldIssuer is not null)
        {
            // As on the sign-in settings page: an Admin pointing HomePort at the directory under a new address moves its links.
            await DirectoryLinks.MoveToIssuerAsync(db, oldIssuer, Issuer(Section(SettingsMap.LdapSection)), now, cancellationToken);
        }

        return null;
    }

    private async Task ApplyWidgetsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        if (_widgets.Count == 0)
        {
            return;
        }

        var items = await db.HomepageItems.OrderBy(i => i.Id).ToListAsync(cancellationToken);
        foreach (var (widget, change) in _widgets)
        {
            var item = items.Find(i => i.Type == widget.Type);
            var defaultOrder = widget.OrderKeys.Min(k => k.Default);
            if (item is null)
            {
                // A saved-back config sends every widget's defaults; only make a row when something differs.
                var unchanged = change.Enabled != true &&
                                (change.GroupId ?? GroupLevels.CoAdmin) == GroupLevels.CoAdmin &&
                                (change.Order ?? defaultOrder) == defaultOrder;
                if (unchanged)
                {
                    continue;
                }

                item = new HomepageItem { Type = widget.Type, RequiredGroupId = GroupLevels.CoAdmin, Order = defaultOrder };
                db.HomepageItems.Add(item);
                items.Add(item);
            }

            item.Enabled = change.Enabled ?? item.Enabled;
            item.RequiredGroupId = change.GroupId ?? item.RequiredGroupId;
            item.Order = change.Order ?? item.Order;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Issuer(JsonObject ldap) =>
        PasswordSignIn.DirectoryIssuer(ldap.Deserialize<LdapSettings>(JsonSerializerOptions.Web) ?? new LdapSettings());

    private sealed class WidgetChange
    {
        public bool? Enabled { get; set; }

        public int? GroupId { get; set; }

        public int? Order { get; set; }
    }
}
