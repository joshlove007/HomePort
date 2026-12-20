using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;

namespace HomePort.Web.Backups;

/// <summary>
/// The key ring that came with an archive, opened on its own, only to read the archive's protected values back
/// (<see cref="ArchiveSecrets"/>). Its keys never join the live key ring: key files are stored unencrypted, so whoever
/// made the archive knows them, and Data Protection picks keys to protect new data by their (attacker-written) dates.
/// Each key file is checked strictly before Data Protection reads it (no DTD, size cap, only the standard AES
/// descriptor with an unencrypted master key, id matching the file name) and written again from its parts into an
/// owner-only folder in <c>backup-work/</c>, which is deleted when this is disposed (or, after a crash, by
/// <see cref="BackupFolders.DeleteAbandoned"/>).
/// </summary>
internal sealed partial class ArchiveKeyRing : IDisposable
{
    private static readonly XNamespace DataProtection = "http://schemas.asp.net/2015/03/dataProtection";
    private static readonly string[] Encryptions = ["AES_128_CBC", "AES_192_CBC", "AES_256_CBC", "AES_128_GCM", "AES_192_GCM", "AES_256_GCM"];
    private static readonly string[] Validations = ["HMACSHA256", "HMACSHA512"];
    private static readonly string DeserializerName = typeof(AuthenticatedEncryptorDescriptorDeserializer).FullName!;
    private static readonly string[] KeyElements = ["creationDate", "activationDate", "expirationDate", "descriptor"];

    private readonly ServiceProvider _services;

    private ArchiveKeyRing(string folder, ServiceProvider services)
    {
        Folder = folder;
        _services = services;
        Provider = services.GetRequiredService<IDataProtectionProvider>();
    }

    /// <summary>The temporary key folder.</summary>
    public string Folder { get; }

    /// <summary>Only ever used to unprotect.</summary>
    public IDataProtectionProvider Provider { get; }

    /// <summary>
    /// Opens the keys in <paramref name="archiveKeys"/> (an archive's <c>keys/</c>), or null when it has none that pass
    /// the checks. Refused key files are named in <paramref name="warnings"/>.
    /// </summary>
    public static ArchiveKeyRing? Open(string archiveKeys, string dataPath, List<string> warnings)
    {
        if (!Directory.Exists(archiveKeys))
        {
            return null;
        }

        var folder = BackupFolders.Claim(dataPath, "keyring-");
        PrivateDirectory.Ensure(folder);
        try
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(archiveKeys, "key-*.xml").Order(StringComparer.Ordinal))
            {
                if (Sanitize(file) is not { } key)
                {
                    warnings.Add($"The key {Path.GetFileName(file)} in the archive isn't a plain Data Protection key, so it wasn't used.");
                    continue;
                }

                using (var stream = BackupFolders.CreatePrivate(Path.Combine(folder, $"key-{key.Id:D}.xml")))
                {
                    key.Xml.Save(stream);
                }

                count++;
            }

            if (count == 0)
            {
                BackupFolders.Release(folder);
                return null;
            }

            // HomePort's application name, so the archive's payloads open; no logging, no XML encryption. If none of its
            // keys can be a default, Data Protection may add one, in the throwaway folder; this ring never protects anything.
            var services = new ServiceCollection();
            services.AddDataProtection()
                .SetApplicationName(HostingSetup.DataProtectionApplicationName)
                .PersistKeysToFileSystem(new DirectoryInfo(folder));
            return new ArchiveKeyRing(folder, services.BuildServiceProvider());
        }
        catch
        {
            BackupFolders.Release(folder);
            throw;
        }
    }

    public void Dispose()
    {
        _services.Dispose();
        BackupFolders.Release(Folder);
    }

    /// <summary>The key in <paramref name="path"/> rebuilt from its parts, or null when it breaks any rule.</summary>
    internal static (Guid Id, XElement Xml)? Sanitize(string path)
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

        var outer = root.Element("descriptor")!;
        if (!OnlyAttributes(outer, "deserializerType") || !IsStandardDeserializer((string?)outer.Attribute("deserializerType")) ||
            outer.Elements().ToList() is not [{ Name.LocalName: "descriptor", Name.NamespaceName: "" } inner] || inner.HasAttributes ||
            Descriptor(inner) is not { } descriptor)
        {
            return null;
        }

        var xml = new XElement("key",
            new XAttribute("id", id.ToString("D")),
            new XAttribute("version", 1),
            new XElement("creationDate", created),
            new XElement("activationDate", activated),
            new XElement("expirationDate", expires),
            new XElement("descriptor",
                new XAttribute("deserializerType", typeof(AuthenticatedEncryptorDescriptorDeserializer).AssemblyQualifiedName!),
                new XElement("descriptor",
                    new XElement("encryption", new XAttribute("algorithm", descriptor.Encryption)),
                    descriptor.Validation is null ? null : new XElement("validation", new XAttribute("algorithm", descriptor.Validation)),
                    new XElement("masterKey",
                        new XAttribute(XNamespace.Xmlns + "p4", DataProtection),
                        new XAttribute(DataProtection + "requiresEncryption", "true"),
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

    [GeneratedRegex(@"^key-([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.xml\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyFileName();
}
