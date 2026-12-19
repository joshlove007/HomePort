using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;

namespace HomePort.Web.Backups;

/// <summary>
/// Brings Data Protection keys from an archive into a key ring, for decrypting only. Key files are stored unencrypted,
/// so whoever made the archive knows them: copied as they are, a planted key with a later activation and a far
/// expiration would become the default key for every new secret. So each key is parsed strictly and written again
/// from its parts: only the standard AES descriptor with an unencrypted master key, an id matching its file name, made
/// and activated no later than the archive, and expiring no later than the import, so Data Protection can still
/// decrypt with it but never picks it to protect anything. A key whose id is already in the ring is left out (the
/// ring's own key wins).
/// </summary>
internal static partial class KeyRingImport
{
    private static readonly XNamespace DataProtection = "http://schemas.asp.net/2015/03/dataProtection";
    private static readonly string[] Encryptions = ["AES_128_CBC", "AES_192_CBC", "AES_256_CBC", "AES_128_GCM", "AES_192_GCM", "AES_256_GCM"];
    private static readonly string[] Validations = ["HMACSHA256", "HMACSHA512"];
    private static readonly string DeserializerName = typeof(AuthenticatedEncryptorDescriptorDeserializer).FullName!;
    private static readonly string[] KeyElements = ["creationDate", "activationDate", "expirationDate", "descriptor"];

    /// <summary>
    /// Adds the keys in <paramref name="source"/> to the key ring folder <paramref name="target"/> (see the class) and
    /// returns how many it added. Keys it refuses are named in <paramref name="warnings"/>.
    /// </summary>
    public static int Merge(string source, string target, DateTime archiveCreated, DateTime now, List<string> warnings)
    {
        if (!Directory.Exists(source))
        {
            return 0;
        }

        var existing = ExistingIds(target);
        var added = 0;
        foreach (var file in Directory.EnumerateFiles(source, "key-*.xml").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (Sanitize(file, archiveCreated, now) is not { } key)
            {
                warnings.Add($"The key {name} from the archive was left out: it isn't a plain Data Protection key made before the archive.");
                continue;
            }

            if (!existing.Add(key.Id))
            {
                continue;
            }

            var temporary = Path.Combine(target, $".{Guid.NewGuid():N}.tmp");
            using (var stream = BackupFolders.CreatePrivate(temporary))
            {
                key.Xml.Save(stream);
            }

            File.Move(temporary, Path.Combine(target, $"key-{key.Id:D}.xml"));
            added++;
        }

        return added;
    }

    /// <summary>The key in <paramref name="path"/> rebuilt for decrypting only, or null when it breaks any rule.</summary>
    internal static (Guid Id, XElement Xml)? Sanitize(string path, DateTime archiveCreated, DateTime now)
    {
        if (KeyFileName().Match(Path.GetFileName(path)) is not { Success: true } match || new FileInfo(path).Length > 64 * 1024 ||
            Load(path) is not { } root)
        {
            return null;
        }

        var nameId = Guid.Parse(match.Groups[1].ValueSpan);
        if (root.Name != "key" || !OnlyAttributes(root, "id", "version") || (string?)root.Attribute("version") != "1" ||
            !Guid.TryParseExact((string?)root.Attribute("id"), "D", out var id) || id != nameId ||
            !ExactlyElements(root, KeyElements) ||
            Date(root, "creationDate") is not { } created || Date(root, "activationDate") is not { } activated || Date(root, "expirationDate") is not { } expires)
        {
            return null;
        }

        // Made or activated after the archive: it can't have protected anything in it.
        var newest = new DateTimeOffset(DateTime.SpecifyKind(archiveCreated, DateTimeKind.Utc));
        if (created > newest || activated > newest)
        {
            return null;
        }

        var outer = root.Element("descriptor")!;
        if (!OnlyAttributes(outer, "deserializerType") || !IsStandardDeserializer((string?)outer.Attribute("deserializerType")) ||
            outer.Elements().ToList() is not [{ Name.LocalName: "descriptor", Name.NamespaceName: "" } inner] || inner.HasAttributes ||
            Descriptor(inner) is not { } descriptor)
        {
            return null;
        }

        var importedAt = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc));
        var xml = new XElement("key",
            new XAttribute("id", id.ToString("D")),
            new XAttribute("version", 1),
            new XElement("creationDate", created),
            new XElement("activationDate", activated),
            new XElement("expirationDate", expires < importedAt ? expires : importedAt),
            new XElement("descriptor",
                new XAttribute("deserializerType", typeof(AuthenticatedEncryptorDescriptorDeserializer).AssemblyQualifiedName!),
                new XElement("descriptor",
                    new XElement("encryption", new XAttribute("algorithm", descriptor.Encryption)),
                    descriptor.Validation is null ? null : new XElement("validation", new XAttribute("algorithm", descriptor.Validation)),
                    new XElement("masterKey",
                        new XAttribute(XNamespace.Xmlns + "p4", DataProtection),
                        new XAttribute(DataProtection + "requiresEncryption", "true"),
                        new XComment(" Warning: the key below is in an unencrypted form. "),
                        new XElement("value", Convert.ToBase64String(descriptor.MasterKey))))));
        return (id, xml);
    }

    private static (string Encryption, string? Validation, byte[] MasterKey)? Descriptor(XElement inner)
    {
        var gcm = (string?)inner.Element("encryption")?.Attribute("algorithm") is { } algorithm && algorithm.EndsWith("_GCM", StringComparison.Ordinal);
        if (!ExactlyElements(inner, gcm ? ["encryption", "masterKey"] : ["encryption", "validation", "masterKey"]))
        {
            return null;
        }

        var encryption = inner.Element("encryption")!;
        var validation = inner.Element("validation");
        var masterKey = inner.Element("masterKey")!;
        var encryptionName = (string?)encryption.Attribute("algorithm");
        var validationName = (string?)validation?.Attribute("algorithm");
        if (!OnlyAttributes(encryption, "algorithm") || !Encryptions.Contains(encryptionName, StringComparer.Ordinal) ||
            (validation is not null && (!OnlyAttributes(validation, "algorithm") || !Validations.Contains(validationName, StringComparer.Ordinal))) ||
            encryption.HasElements || validation?.HasElements == true)
        {
            return null;
        }

        // Only the unencrypted form: <masterKey p4:requiresEncryption="true"><value>base64</value></masterKey>.
        if (masterKey.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != DataProtection + "requiresEncryption") ||
            !ExactlyElements(masterKey, ["value"]) || masterKey.Element("value") is not { HasElements: false } value)
        {
            return null;
        }

        var bytes = new byte[256];
        return Convert.TryFromBase64String(value.Value.Trim(), bytes, out var length) && length is >= 16 and <= 256
            ? (encryptionName!, validationName, bytes[..length])
            : null;
    }

    private static bool IsStandardDeserializer(string? type) =>
        type is not null && (type == DeserializerName || type.StartsWith(DeserializerName + ",", StringComparison.Ordinal));

    private static DateTimeOffset? Date(XElement root, string name)
    {
        var element = root.Element(name)!;
        if (element.HasAttributes || element.HasElements)
        {
            return null;
        }

        try
        {
            return XmlConvert.ToDateTimeOffset(element.Value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // Each named element exactly once, nothing else (comments and white space aside), none in a namespace.
    private static bool ExactlyElements(XElement parent, string[] names)
    {
        var children = parent.Elements().ToList();
        return children.Count == names.Length &&
            children.All(child => child.Name.NamespaceName.Length == 0) &&
            names.All(name => children.Count(child => child.Name.LocalName == name) == 1);
    }

    private static bool OnlyAttributes(XElement element, params string[] names) =>
        element.Attributes().All(a => a.Name.NamespaceName.Length == 0 && names.Contains(a.Name.LocalName, StringComparer.Ordinal));

    private static XElement? Load(string path)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 };
        try
        {
            using var reader = XmlReader.Create(path, settings);
            return XDocument.Load(reader).Root;
        }
        catch (Exception exception) when (exception is XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Ids already in the ring, from the file names and from the keys themselves.
    private static HashSet<Guid> ExistingIds(string folder)
    {
        var ids = new HashSet<Guid>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
        {
            if (KeyFileName().Match(Path.GetFileName(file)) is { Success: true } match)
            {
                ids.Add(Guid.Parse(match.Groups[1].ValueSpan));
            }

            if (Load(file) is { Name.LocalName: "key" } key && Guid.TryParse((string?)key.Attribute("id"), out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    [GeneratedRegex(@"^key-([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.xml\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyFileName();
}
