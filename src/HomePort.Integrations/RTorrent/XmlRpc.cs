using System.Globalization;
using System.Text;
using System.Xml;

namespace HomePort.Integrations.RTorrent;

/// <summary>An XML-RPC answer: the returned value, or a fault with its code.</summary>
public sealed record XmlRpcAnswer(object? Value, int? FaultCode)
{
    public bool IsFault => FaultCode is not null;
}

/// <summary>
/// The little of XML-RPC (the public specification at xmlrpc.com) rTorrent needs: a call with string parameters, and a
/// reader for the answer. The reader never trusts the document: no DTD (so no entities, internal or external), no
/// resolver, a size limit and a nesting limit; anything else is a <see cref="FormatException"/>. Values read as
/// <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>, lists and string-keyed
/// dictionaries; <c>base64</c> and <c>nil</c> read as null.
/// </summary>
public static class XmlRpc
{
    /// <summary>The deepest nesting of arrays and structs read; rTorrent's answers are two deep.</summary>
    public const int MaxDepth = 16;

    /// <summary>A <c>methodCall</c> document, UTF-8.</summary>
    public static byte[] Call(string method, IEnumerable<string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("methodCall");
            writer.WriteElementString("methodName", method);
            writer.WriteStartElement("params");
            foreach (var parameter in parameters)
            {
                writer.WriteStartElement("param");
                writer.WriteStartElement("value");
                writer.WriteElementString("string", parameter);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return stream.ToArray();
    }

    /// <summary>Reads a <c>methodResponse</c>; anything that isn't one (or breaks a limit) throws <see cref="FormatException"/>.</summary>
    public static XmlRpcAnswer Read(byte[] body, int maxCharacters)
    {
        ArgumentNullException.ThrowIfNull(body);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(body, writable: false), settings);
            reader.MoveToContent();
            Expect(reader, "methodResponse");
            reader.Read();
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "fault")
            {
                reader.Read();
                var fault = FaultCode(ReadValue(reader, 0));
                ReadEnd(reader, "fault");
                ReadDocumentEnd(reader);
                return new XmlRpcAnswer(null, fault);
            }

            Expect(reader, "params");
            reader.Read();
            Expect(reader, "param");
            reader.Read();
            var value = ReadValue(reader, 0);
            ReadEnd(reader, "param");
            ReadEnd(reader, "params");
            ReadDocumentEnd(reader);
            return new XmlRpcAnswer(value, null);
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or DecoderFallbackException)
        {
            throw new FormatException("Not an XML-RPC answer.", exception);
        }
    }

    /// <summary>The value the reader is on (a <c>value</c> element), leaving the reader after it.</summary>
    private static object? ReadValue(XmlReader reader, int depth)
    {
        Expect(reader, "value");
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return string.Empty;
        }

        reader.Read();
        object? value = reader.NodeType switch
        {
            // A value without a type is a string.
            XmlNodeType.Text or XmlNodeType.CDATA => reader.ReadContentAsString(),
            XmlNodeType.EndElement => string.Empty,
            XmlNodeType.Element => ReadTyped(reader, depth),
            _ => throw new FormatException("Unexpected XML-RPC content."),
        };
        ReadEnd(reader, "value");
        return value;
    }

    private static object? ReadTyped(XmlReader reader, int depth)
    {
        switch (reader.LocalName)
        {
            case "string" or "dateTime.iso8601":
                return reader.ReadElementContentAsString();
            case "i4" or "i8" or "int":
                return long.TryParse(reader.ReadElementContentAsString().Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    ? number
                    : throw new FormatException("Not an XML-RPC integer.");
            case "double":
                return double.TryParse(reader.ReadElementContentAsString().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real)
                    ? real
                    : throw new FormatException("Not an XML-RPC double.");
            case "boolean":
                return reader.ReadElementContentAsString().Trim() == "1";
            case "base64":
                // Read as text so an element inside it is refused, not skipped over unchecked.
                _ = reader.ReadElementContentAsString();
                return null;
            case "nil":
                return reader.ReadElementContentAsString().Length == 0 ? null : throw new FormatException("An XML-RPC nil isn't empty.");
            case "array":
                return ReadArray(reader, depth + 1);
            case "struct":
                return ReadStruct(reader, depth + 1);
            default:
                throw new FormatException("Unknown XML-RPC type.");
        }
    }

    private static List<object?> ReadArray(XmlReader reader, int depth)
    {
        CheckDepth(depth);
        var items = new List<object?>();
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return items;
        }

        reader.Read();
        Expect(reader, "data");
        if (reader.IsEmptyElement)
        {
            reader.Read();
        }
        else
        {
            reader.Read();
            while (reader.NodeType == XmlNodeType.Element)
            {
                items.Add(ReadValue(reader, depth));
            }

            ReadEnd(reader, "data");
        }

        ReadEnd(reader, "array");
        return items;
    }

    private static Dictionary<string, object?> ReadStruct(XmlReader reader, int depth)
    {
        CheckDepth(depth);
        var members = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return members;
        }

        reader.Read();
        while (reader.NodeType == XmlNodeType.Element)
        {
            Expect(reader, "member");
            reader.Read();
            Expect(reader, "name");
            var name = reader.ReadElementContentAsString();
            members[name] = ReadValue(reader, depth);
            ReadEnd(reader, "member");
        }

        ReadEnd(reader, "struct");
        return members;
    }

    private static int FaultCode(object? fault) =>
        fault is Dictionary<string, object?> members && members.TryGetValue("faultCode", out var code) && code is long number &&
        number is >= int.MinValue and <= int.MaxValue
            ? (int)number
            : throw new FormatException("Not an XML-RPC fault.");

    private static void CheckDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new FormatException("XML-RPC answer nested too deeply.");
        }
    }

    private static void Expect(XmlReader reader, string name)
    {
        if (reader.NodeType != XmlNodeType.Element || reader.LocalName != name)
        {
            throw new FormatException("Unexpected XML-RPC content.");
        }
    }

    /// <summary>The closing <c>methodResponse</c> and then nothing more: a cut-off or padded answer isn't one.</summary>
    private static void ReadDocumentEnd(XmlReader reader)
    {
        ReadEnd(reader, "methodResponse");
        // The reader skips trailing whitespace and comments and throws on a second element, so anything left is junk.
        if (!reader.EOF)
        {
            throw new FormatException("Content after the XML-RPC answer.");
        }
    }

    private static void ReadEnd(XmlReader reader, string name)
    {
        if (reader.NodeType != XmlNodeType.EndElement || reader.LocalName != name)
        {
            throw new FormatException("Unexpected XML-RPC content.");
        }

        reader.Read();
    }
}
