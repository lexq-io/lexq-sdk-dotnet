using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace LexQ;

/// <summary>
/// Reads a JSON document as Dictionary&lt;string, object?&gt;, List&lt;object?&gt;, string,
/// <see cref="LexqDecimal"/>, bool, and null values. System.Text.Json refuses an unpaired surrogate,
/// which LexQ returns as a \uXXXX escape. A key never picks a type.
/// </summary>
internal ref struct BodyReader
{
    // What is wrong with a body, in words that follow the status of the answer. None quotes the body.
    private const string NotJson = " with a body that is not JSON";
    private static readonly string s_tooDeep = string.Create(CultureInfo.InvariantCulture, $" with a body nested deeper than {Contract.MaxResponseNestingDepth} levels");
    private static readonly string s_longNumber = string.Create(CultureInfo.InvariantCulture, $" with a number longer than {Contract.MaxResponseNumberLength} characters");

    // Where the plain part of a string ends: at its closing quote, at an escape, or at a control
    // character, which JSON does not allow in a string.
    private static readonly SearchValues<byte> s_endOfPlainText = SearchValues.Create([(byte)'"', (byte)'\\', .. Enumerable.Range(0, ' ').Select(control => (byte)control)]);

    private static readonly object s_true = true;
    private static readonly object s_false = false;

    private readonly ReadOnlySpan<byte> _body;
    private int _at;

    private BodyReader(ReadOnlySpan<byte> body) => _body = body;

    /// <summary>Reads the document. Returns null, or what is wrong with the body.</summary>
    internal static string? Read(ReadOnlySpan<byte> body, out object? document)
    {
        document = null;
        return Utf8.IsValid(body) ? new BodyReader(body).Document(out document) : NotJson;
    }

    /// <summary>
    /// Returns the text of a JSON string without its quotes, or null when it does not hold one. An
    /// escape of an unpaired surrogate becomes that surrogate.
    /// </summary>
    internal static string? ReadText(ReadOnlySpan<byte> escaped)
    {
        if (!Utf8.IsValid(escaped))
        {
            return null;
        }
        var reader = new BodyReader(escaped);
        return reader.Text(endsAtQuote: false);
    }

    /// <summary>An object or a list that is open, and the key of the value being read into it.</summary>
    private struct Holder
    {
        internal Dictionary<string, object?>? Object;
        internal List<object?>? List;
        internal string Key;
    }

    // Reads without calling itself, so the depth of a body never grows the stack.
    private string? Document(out object? document)
    {
        document = null;
        var holders = new Stack<Holder>();
        while (true)
        {
            SkipSpace();
            object? value;
            if (Skip('{') || Skip('['))
            {
                if (holders.Count == Contract.MaxResponseNestingDepth)
                {
                    return s_tooDeep;
                }
                bool isObject = _body[_at - 1] == '{';
                SkipSpace();
                if (isObject && !Skip('}'))
                {
                    if (Key() is not { } key)
                    {
                        return NotJson;
                    }
                    holders.Push(new Holder { Object = new(), Key = key });
                    continue;
                }
                if (!isObject && !Skip(']'))
                {
                    holders.Push(new Holder { List = [], Key = "" });
                    continue;
                }
                value = isObject ? new Dictionary<string, object?>() : new List<object?>();
            }
            else if (Scalar(out value) is { } problem)
            {
                return problem;
            }

            // Puts the value where it belongs, and closes each object and list that ends after it.
            while (true)
            {
                SkipSpace();
                if (!holders.TryPop(out Holder holder))
                {
                    document = value;
                    return _at == _body.Length ? null : NotJson;
                }
                if (holder.Object is { } members)
                {
                    // The last value of a repeated key counts.
                    members[holder.Key] = value;
                }
                else
                {
                    holder.List!.Add(value);
                }
                if (Skip(','))
                {
                    if (holder.Object is not null)
                    {
                        SkipSpace();
                        if (Key() is not { } key)
                        {
                            return NotJson;
                        }
                        holder.Key = key;
                    }
                    holders.Push(holder);
                    break;
                }
                if (!Skip(holder.Object is null ? ']' : '}'))
                {
                    return NotJson;
                }
                value = (object?)holder.Object ?? holder.List;
            }
        }
    }

    // Reads a value that is neither an object nor a list. Returns null, or what is wrong with it.
    private string? Scalar(out object? value)
    {
        value = null;
        if (Skip('"'))
        {
            value = Text(endsAtQuote: true);
            return value is null ? NotJson : null;
        }
        if (Skip("true"u8))
        {
            value = s_true;
            return null;
        }
        if (Skip("false"u8))
        {
            value = s_false;
            return null;
        }
        if (Skip("null"u8))
        {
            return null;
        }
        int length = JsonNumber.Length(_body[_at..]);
        if (length == 0)
        {
            return NotJson;
        }
        if (length > Contract.MaxResponseNumberLength)
        {
            return s_longNumber;
        }
        value = LexqDecimal.FromJson(Encoding.ASCII.GetString(_body.Slice(_at, length)));
        _at += length;
        return null;
    }

    // Reads a key and the colon after it. Returns null when they are not there.
    private string? Key()
    {
        string? key = Skip('"') ? Text(endsAtQuote: true) : null;
        SkipSpace();
        return Skip(':') ? key : null;
    }

    // Reads the rest of a string, after its opening quote. Returns null when it is not one.
    private string? Text(bool endsAtQuote)
    {
        StringBuilder? text = null;
        while (true)
        {
            ReadOnlySpan<byte> rest = _body[_at..];
            int plain = rest.IndexOfAny(s_endOfPlainText);
            bool ends = plain < 0 ? !endsAtQuote : endsAtQuote && rest[plain] == '"';
            if (ends)
            {
                string last = Encoding.UTF8.GetString(plain < 0 ? rest : rest[..plain]);
                _at += plain < 0 ? rest.Length : plain + 1;
                return text is null ? last : text.Append(last).ToString();
            }
            if (plain < 0 || rest[plain] != '\\')
            {
                return null;
            }
            text ??= new StringBuilder();
            text.Append(Encoding.UTF8.GetString(rest[..plain]));
            _at += plain + 1;
            if (Escape() is not { } escaped)
            {
                return null;
            }
            // The two halves of a surrogate pair come from two escapes, and side by side they are the pair.
            text.Append(escaped);
        }
    }

    // Reads the rest of an escape, after its backslash. Returns null when it is not one.
    private char? Escape()
    {
        if (_at == _body.Length)
        {
            return null;
        }
        byte escape = _body[_at++];
        switch (escape)
        {
            case (byte)'"' or (byte)'\\' or (byte)'/':
                return (char)escape;
            case (byte)'b':
                return '\b';
            case (byte)'f':
                return '\f';
            case (byte)'n':
                return '\n';
            case (byte)'r':
                return '\r';
            case (byte)'t':
                return '\t';
            case (byte)'u' when _at + 4 <= _body.Length && ushort.TryParse(_body.Slice(_at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort unit):
                _at += 4;
                return (char)unit;
            default:
                return null;
        }
    }

    // Skips the white space that JSON allows.
    private void SkipSpace()
    {
        while (_at < _body.Length && _body[_at] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r')
        {
            _at++;
        }
    }

    // Skips a character if it comes next, and says whether it did.
    private bool Skip(char character)
    {
        if (_at == _body.Length || _body[_at] != character)
        {
            return false;
        }
        _at++;
        return true;
    }

    // Skips a word if it comes next, and says whether it did.
    private bool Skip(ReadOnlySpan<byte> word)
    {
        if (!_body[_at..].StartsWith(word))
        {
            return false;
        }
        _at += word.Length;
        return true;
    }
}
