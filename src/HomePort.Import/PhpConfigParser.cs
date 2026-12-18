using System.Globalization;
using System.Text;

namespace HomePort.Import;

/// <summary>
/// Reads the array literal in Organizr's <c>config.php</c> without executing anything (docs/spec/data-model.md §2).
/// Accepts only <c>&lt;?php return [ 'key' =&gt; value, ... ];</c> with literal values; anything else fails with the line number.
/// Values come back as <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="bool"/>, null or a
/// nested <see cref="OrderedDictionary{TKey,TValue}"/>.
/// </summary>
internal sealed class PhpConfigParser
{
    private readonly string _text;
    private int _position;
    private int _line = 1;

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
            Advance(5);
        }

        SkipTrivia();
        var word = ReadWord();
        if (!word.Equals("return", StringComparison.OrdinalIgnoreCase))
        {
            throw Error($"expected 'return', found {(word.Length == 0 ? Describe() : "unquoted text")}");
        }

        var result = ParseArray();
        SkipTrivia();
        if (Peek(";"))
        {
            Advance(1);
        }

        SkipTrivia();
        if (Peek("?>"))
        {
            Advance(2);
        }

        SkipTrivia();
        if (_position < _text.Length)
        {
            throw Error($"unexpected {Describe()} after the configuration array");
        }

        return result;
    }

    private OrderedDictionary<string, object?> ParseArray()
    {
        SkipTrivia();
        char close;
        if (Peek("["))
        {
            close = ']';
            Advance(1);
        }
        else if (PeekWord().Equals("array", StringComparison.OrdinalIgnoreCase))
        {
            ReadWord();
            SkipTrivia();
            Expect('(');
            close = ')';
        }
        else
        {
            throw Error($"expected an array, found {Describe()}");
        }

        var entries = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
        while (true)
        {
            SkipTrivia();
            if (Peek(close.ToString()))
            {
                Advance(1);
                return entries;
            }

            var key = ParseKey();
            SkipTrivia();
            if (!Peek("=>"))
            {
                throw Error($"expected '=>' after key '{key}', found {Describe()}");
            }

            Advance(2);
            // PHP keeps the last of duplicate keys.
            entries[key] = ParseValue();
            SkipTrivia();
            if (Peek(","))
            {
                Advance(1);
            }
            else if (!Peek(close.ToString()))
            {
                throw Error($"expected ',' or '{close}', found {Describe()}");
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
            var number = ParseNumber();
            return number is long integer
                ? integer.ToString(CultureInfo.InvariantCulture)
                : throw Error("array keys must be strings or integers");
        }

        throw Error($"expected a quoted key, found {Describe()}");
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

        var word = PeekWord();
        switch (word.ToLowerInvariant())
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
            case "":
                throw Error($"expected a value, found {Describe()}");
            default:
                // Constants, function calls, heredoc and the like: config.php is data, never code.
                throw Error("unquoted text is not a literal value (only strings, numbers, true/false/null and arrays are allowed)");
        }
    }

    private string ParseString()
    {
        var quote = Current();
        var startLine = _line;
        Advance(1);
        var value = new StringBuilder();
        while (true)
        {
            if (_position >= _text.Length)
            {
                _line = startLine;
                throw Error("unterminated string");
            }

            var c = Current();
            Advance(1);
            if (c == quote)
            {
                return value.ToString();
            }

            if (quote == '"' && c == '$')
            {
                throw Error("'$' in a double-quoted string (variable interpolation isn't allowed)");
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
                Advance(1);
            }
        }
    }

    private object ParseNumber()
    {
        var start = _position;
        if (Current() is '-' or '+')
        {
            Advance(1);
        }

        while (_position < _text.Length && (char.IsAsciiDigit(Current()) || Current() is '.' or 'e' or 'E' ||
               (Current() is '-' or '+' && _text[_position - 1] is 'e' or 'E')))
        {
            Advance(1);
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

        throw Error("malformed number");
    }

    private void SkipTrivia()
    {
        while (_position < _text.Length)
        {
            var c = Current();
            if (char.IsWhiteSpace(c))
            {
                Advance(1);
            }
            else if (c == '#' || Peek("//"))
            {
                while (_position < _text.Length && Current() != '\n')
                {
                    Advance(1);
                }
            }
            else if (Peek("/*"))
            {
                var startLine = _line;
                var end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    _line = startLine;
                    throw Error("unterminated comment");
                }

                Advance(end + 2 - _position);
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
        Advance(word.Length);
        return word;
    }

    private void Expect(char c)
    {
        if (!Peek(c.ToString()))
        {
            throw Error($"expected '{c}', found {Describe()}");
        }

        Advance(1);
    }

    private char Current() => _position < _text.Length ? _text[_position] : '\0';

    private bool Peek(string expected, bool ignoreCase = false) =>
        string.Compare(_text, _position, expected, 0, expected.Length, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;

    private void Advance(int count)
    {
        for (var i = 0; i < count && _position < _text.Length; i++, _position++)
        {
            if (_text[_position] == '\n')
            {
                _line++;
            }
        }
    }

    private string Describe()
    {
        if (_position >= _text.Length)
        {
            return "the end of the file";
        }

        var word = PeekWord();
        // Never echo words or values: an unquoted value could be a secret.
        return PeekWord().Length > 0 ? "unquoted text" : $"'{Current()}'";
    }

    private ImportException Error(string message) => new($"config.php line {_line}: {message}. The file is read as data only and never run.");
}
