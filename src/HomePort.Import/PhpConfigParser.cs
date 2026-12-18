using System.Globalization;
using System.Text;

namespace HomePort.Import;

/// <summary>
/// Reads the array literal in Organizr's <c>config.php</c> without executing anything (docs/spec/data-model.md §2).
/// Accepts only <c>&lt;?php return [ 'key' =&gt; value, ... ];</c> with literal values; anything else fails with the line
/// and column. Error messages are fixed texts and never quote the file, since any part of it could be a secret.
/// Values come back as <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>, null or a
/// nested <see cref="OrderedDictionary{TKey,TValue}"/>.
/// </summary>
internal sealed class PhpConfigParser
{
    /// <summary>Organizr's config nests two levels at most; this keeps a hostile file from exhausting the stack.</summary>
    public const int MaxDepth = 32;

    private readonly string _text;
    private int _position;
    private int _depth;

    private PhpConfigParser(string text) => _text = text;

    public static OrderedDictionary<string, object?> Parse(string text)
    {
        var parser = new PhpConfigParser(text.TrimStart('\uFEFF'));
        return parser.ParseFile();
    }

    private OrderedDictionary<string, object?> ParseFile()
    {
        SkipTrivia();
        if (Peek("<?php", ignoreCase: true))
        {
            _position += 5;
        }

        SkipTrivia();
        var start = _position;
        if (!ReadWord().Equals("return", StringComparison.OrdinalIgnoreCase))
        {
            throw Error("expected 'return [' followed by the settings", start);
        }

        var result = ParseArray();
        SkipTrivia();
        if (Peek(";"))
        {
            _position++;
        }

        SkipTrivia();
        if (Peek("?>"))
        {
            _position += 2;
        }

        SkipTrivia();
        if (_position < _text.Length)
        {
            throw Error("unexpected content after the settings array");
        }

        return result;
    }

    private OrderedDictionary<string, object?> ParseArray()
    {
        SkipTrivia();
        if (++_depth > MaxDepth)
        {
            throw Error($"arrays nested deeper than {MaxDepth} levels");
        }

        char close;
        if (Peek("["))
        {
            close = ']';
            _position++;
        }
        else if (PeekWord().Equals("array", StringComparison.OrdinalIgnoreCase))
        {
            ReadWord();
            SkipTrivia();
            if (!Peek("("))
            {
                throw Error("expected '(' after 'array'");
            }

            _position++;
            close = ')';
        }
        else
        {
            throw Error("expected an array");
        }

        var entries = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
        while (true)
        {
            SkipTrivia();
            if (Peek(close.ToString()))
            {
                _position++;
                _depth--;
                return entries;
            }

            var key = ParseKey();
            SkipTrivia();
            if (!Peek("=>"))
            {
                throw Error("expected '=>' after a key");
            }

            _position += 2;
            // PHP keeps the last of duplicate keys.
            entries[key] = ParseValue();
            SkipTrivia();
            if (Peek(","))
            {
                _position++;
            }
            else if (!Peek(close.ToString()))
            {
                throw Error($"expected ',' or '{close}' after a value");
            }
        }
    }

    private string ParseKey()
    {
        var current = Current();
        if (current is '\'' or '"')
        {
            return ParseString();
        }

        if (current is '-' or '+' || char.IsAsciiDigit(current))
        {
            var start = _position;
            return ParseNumber() is long integer
                ? integer.ToString(CultureInfo.InvariantCulture)
                : throw Error("array keys must be strings or integers", start);
        }

        throw Error("expected a quoted key");
    }

    private object? ParseValue()
    {
        SkipTrivia();
        var current = Current();
        if (current is '\'' or '"')
        {
            return ParseString();
        }

        if (current is '[')
        {
            return ParseArray();
        }

        if (current is '-' or '+' or '.' || char.IsAsciiDigit(current))
        {
            return ParseNumber();
        }

        switch (PeekWord().ToLowerInvariant())
        {
            case "true":
                ReadWord();
                return true;
            case "false":
                ReadWord();
                return false;
            case "null":
                ReadWord();
                return null;
            case "array":
                return ParseArray();
            default:
                // Constants, function calls, variables, heredoc and the like: config.php is data, never code.
                throw Error("not a literal value (only quoted strings, numbers, true, false, null and arrays are allowed)");
        }
    }

    private string ParseString()
    {
        var start = _position;
        var quote = Current();
        _position++;
        var value = new StringBuilder();
        while (true)
        {
            if (_position >= _text.Length)
            {
                throw Error("unterminated string", start);
            }

            var c = Current();
            _position++;
            if (c == quote)
            {
                return value.ToString();
            }

            if (quote == '"' && c == '$')
            {
                throw Error("'$' in a double-quoted string (variable interpolation isn't allowed)", _position - 1);
            }

            if (c != '\\' || _position >= _text.Length)
            {
                value.Append(c);
                continue;
            }

            var next = Current();
            var escaped = quote == '\''
                ? next switch { '\\' => "\\", '\'' => "'", _ => null }
                : next switch { '\\' => "\\", '"' => "\"", 'n' => "\n", 't' => "\t", 'r' => "\r", '$' => "$", _ => null };
            if (escaped is null)
            {
                // Any other backslash is kept literally, as PHP does.
                value.Append('\\');
            }
            else
            {
                value.Append(escaped);
                _position++;
            }
        }
    }

    private object ParseNumber()
    {
        var start = _position;
        if (Current() is '-' or '+')
        {
            _position++;
        }

        while (_position < _text.Length && (char.IsAsciiDigit(Current()) || Current() is '.' or 'e' or 'E' ||
               (Current() is '-' or '+' && _text[_position - 1] is 'e' or 'E')))
        {
            _position++;
        }

        var token = _text[start.._position];
        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }

        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
        {
            return real;
        }

        throw Error("malformed number", start);
    }

    private void SkipTrivia()
    {
        while (_position < _text.Length)
        {
            var c = Current();
            if (char.IsWhiteSpace(c))
            {
                _position++;
            }
            else if (c == '#' || Peek("//"))
            {
                while (_position < _text.Length && Current() != '\n')
                {
                    _position++;
                }
            }
            else if (Peek("/*"))
            {
                var end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw Error("unterminated comment");
                }

                _position = end + 2;
            }
            else
            {
                return;
            }
        }
    }

    private string PeekWord()
    {
        var end = _position;
        while (end < _text.Length && (char.IsAsciiLetterOrDigit(_text[end]) || _text[end] == '_'))
        {
            end++;
        }

        return _text[_position..end];
    }

    private string ReadWord()
    {
        var word = PeekWord();
        _position += word.Length;
        return word;
    }

    private char Current() => _position < _text.Length ? _text[_position] : '\0';

    private bool Peek(string expected, bool ignoreCase = false) =>
        string.Compare(_text, _position, expected, 0, expected.Length, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;

    /// <summary>An error at <paramref name="at"/> (default: the current position), with line and column and a fixed reason only.</summary>
    private ImportException Error(string reason, int? at = null)
    {
        var position = Math.Min(at ?? _position, _text.Length);
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < position; i++)
        {
            if (_text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return new ImportException(string.Create(CultureInfo.InvariantCulture,
            $"config.php line {line}, column {position - lineStart + 1}: {reason}. The file is read as data only and never run."));
    }
}
