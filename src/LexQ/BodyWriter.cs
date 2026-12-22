using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LexQ;

/// <summary>
/// Says why the client does not send a request. The message names a value of the facts or contexts by
/// its key path and never quotes it.
/// </summary>
internal sealed class RefusedException(string message) : Exception(message);

/// <summary>
/// Writes the facts and contexts as JSON. System.Text.Json puts U+FFFD in place of an unpaired
/// surrogate, and it runs converters and property getters of the caller's own types.
/// </summary>
internal sealed class BodyWriter
{
    // The characters that end a run of plain ones: a quote, a backslash, a control character, and any
    // half of a surrogate pair.
    private static readonly SearchValues<char> s_notPlain = SearchValues.Create(
        [.. Characters('\0', '\u001f'), '"', '\\', .. Characters('\ud800', '\udfff')]);

    private readonly ArrayBufferWriter<byte> _body = new(512);

    // The key path of the value being written: facts or contexts, then each step from there.
    private readonly List<Step> _path = [];

    // The dictionaries and lists that hold the value being written.
    private readonly List<object> _holders = [];

    /// <summary>A key of an object or, when the key is null, an index of a list.</summary>
    private readonly record struct Step(string? Key, int Index);

    /// <summary>Returns the request body: the facts, and the contexts unless they are null.</summary>
    /// <exception cref="RefusedException">The facts or contexts hold a value that the client does not send.</exception>
    internal static ReadOnlyMemory<byte> Write(IReadOnlyDictionary<string, object?> facts, IReadOnlyDictionary<string, object?>? contexts)
    {
        var writer = new BodyWriter();
        writer.Raw("{\"facts\":"u8);
        writer._path.Add(new Step("facts", 0));
        // The body's outermost braces are the first level, so the facts are the second.
        writer.Value(facts, 2);
        if (contexts is not null)
        {
            writer.Raw(",\"contexts\":"u8);
            writer._path[0] = new Step("contexts", 0);
            writer.Value(contexts, 2);
        }
        writer.Raw("}"u8);
        return writer._body.WrittenMemory;
    }

    /// <summary>Returns the name of a type for a message, or null when it is not one short line of ASCII.</summary>
    internal static string? NameOf(Type type)
    {
        string name = type.ToString();
        return name.Length <= 200 && LogText.IsPrintableAscii(name) ? name : null;
    }

    // Writes one value. level is the level of nesting it takes if it is an object or a list.
    private void Value(object? value, int level)
    {
        switch (value)
        {
            case null:
                Raw("null"u8);
                break;
            case string text:
                Text(text);
                break;
            case bool flag:
                Raw(flag ? "true"u8 : "false"u8);
                break;
            case LexqDecimal number:
                Ascii(number.ToString());
                break;
            case decimal number:
                Number(number);
                break;
            case int number:
                Number(number);
                break;
            case long number:
                Number(number);
                break;
            case double number:
                Floating(number);
                break;
            case float number:
                Floating(number);
                break;
            case short number:
                Number(number);
                break;
            case byte number:
                Number(number);
                break;
            case sbyte number:
                Number(number);
                break;
            case ushort number:
                Number(number);
                break;
            case uint number:
                Number(number);
                break;
            case ulong number:
                Number(number);
                break;
            case nint number:
                Number(number);
                break;
            case nuint number:
                Number(number);
                break;
            case Int128 number:
                Number(number);
                break;
            case UInt128 number:
                Number(number);
                break;
            case BigInteger number:
                Ascii(number.ToString("D", CultureInfo.InvariantCulture));
                break;
            case JsonElement element:
                Element(element, level);
                break;
            default:
                Container(value, level);
                break;
        }
    }

    // Writes a dictionary or a list, and refuses everything else.
    private void Container(object value, int level)
    {
        // Some dictionaries are lists too, such as OrderedDictionary.
        bool isObject = value is IReadOnlyDictionary<string, object?> or IDictionary<string, object?> or IDictionary;
        if (!isObject)
        {
            // JSON has no form for bytes or for an array with more than one dimension. To .NET, an sbyte[]
            // is a collection of bytes too.
            if (value is not IEnumerable || value is JsonNode or Array { Rank: > 1 } || (value is IEnumerable<byte> && value.GetType() != typeof(sbyte[])))
            {
                throw Refused(NameOf(value.GetType()) is { } name ? $"has type {name}, which the client does not send" : "has a type the client does not send");
            }
            if (value is not (IList or IList<object?> or IReadOnlyList<object?>))
            {
                throw Refused(NameOf(value.GetType()) is { } name
                    ? $"has type {name}, a collection whose order the client cannot rely on"
                    : "is a collection whose order the client cannot rely on");
            }
        }
        CheckLevel(level);
        foreach (object holder in _holders)
        {
            if (ReferenceEquals(holder, value))
            {
                throw Refused("contains itself, which JSON cannot carry");
            }
        }
        _holders.Add(value);
        if (!isObject)
        {
            Raw("["u8);
            int index = 0;
            foreach (object? item in (IEnumerable)value)
            {
                Item(index++, item, level);
            }
            Raw("]"u8);
        }
        else
        {
            Raw("{"u8);
            var names = new HashSet<string>();
            if (value is IEnumerable<KeyValuePair<string, object?>> members)
            {
                foreach ((string name, object? member) in members)
                {
                    Member(names, name, member, level);
                }
            }
            else
            {
                foreach (DictionaryEntry member in (IDictionary)value)
                {
                    Member(names, member.Key as string, member.Value, level);
                }
            }
            Raw("}"u8);
        }
        _holders.RemoveAt(_holders.Count - 1);
    }

    // Writes a value that System.Text.Json read. It goes by the text the value was read from, which
    // keeps the digits of a number and an escape of an unpaired surrogate.
    private void Element(JsonElement element, int level)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                CheckLevel(level);
                Raw("{"u8);
                var names = new HashSet<string>();
                foreach (JsonProperty member in element.EnumerateObject())
                {
                    Member(names, Unescaped(JsonMarshal.GetRawUtf8PropertyName(member)), member.Value, level);
                }
                Raw("}"u8);
                break;
            case JsonValueKind.Array:
                CheckLevel(level);
                Raw("["u8);
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Item(index++, item, level);
                }
                Raw("]"u8);
                break;
            case JsonValueKind.String:
                Text(Unescaped(JsonMarshal.GetRawUtf8Value(element)[1..^1]));
                break;
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                Raw(JsonMarshal.GetRawUtf8Value(element));
                break;
            default:
                throw Refused("is a JsonElement that holds no value");
        }
    }

    private string Unescaped(ReadOnlySpan<byte> escaped) =>
        BodyReader.ReadText(escaped) ?? throw Refused("holds bytes that are not UTF-8, which JSON cannot carry");

    private void Member(HashSet<string> names, string? name, object? value, int level)
    {
        if (name is null)
        {
            throw Refused("has a key that is not a string, which JSON cannot carry");
        }
        if (!names.Add(name))
        {
            throw Refused("has the same key twice, which a JSON object should not hold");
        }
        if (names.Count > 1)
        {
            Raw(","u8);
        }
        _path.Add(new Step(name, 0));
        Text(name);
        Raw(":"u8);
        Value(value, level + 1);
        _path.RemoveAt(_path.Count - 1);
    }

    private void Item(int index, object? value, int level)
    {
        if (index > 0)
        {
            Raw(","u8);
        }
        _path.Add(new Step(null, index));
        Value(value, level + 1);
        _path.RemoveAt(_path.Count - 1);
    }

    private void CheckLevel(int level)
    {
        if (level > Contract.MaxRequestNestingDepth)
        {
            throw Refused(string.Create(CultureInfo.InvariantCulture, $"would nest the request body more than {Contract.MaxRequestNestingDepth} levels deep"));
        }
    }

    private void Number<T>(T number) where T : IUtf8SpanFormattable
    {
        int size = 64, written;
        while (!number.TryFormat(_body.GetSpan(size), out written, default, CultureInfo.InvariantCulture))
        {
            size *= 2;
        }
        _body.Advance(written);
    }

    // Writes the shortest text that reads back as the same number.
    private void Floating<T>(T number) where T : IFloatingPointIeee754<T>
    {
        if (!T.IsFinite(number))
        {
            throw Refused($"is {(T.IsNaN(number) ? "NaN" : number > T.Zero ? "Infinity" : "-Infinity")}, which JSON cannot carry");
        }
        Number(number);
    }

    // Writes a string with the escapes that JavaScript's JSON.stringify writes.
    private void Text(ReadOnlySpan<char> text)
    {
        Raw("\""u8);
        while (true)
        {
            int plain = text.IndexOfAny(s_notPlain);
            Encoding.UTF8.GetBytes(plain < 0 ? text : text[..plain], _body);
            if (plain < 0)
            {
                break;
            }
            text = text[plain..];
            if (text.Length > 1 && char.IsSurrogatePair(text[0], text[1]))
            {
                Encoding.UTF8.GetBytes(text[..2], _body);
                text = text[2..];
                continue;
            }
            Ascii(text[0] switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                char other => string.Create(CultureInfo.InvariantCulture, $"\\u{(int)other:x4}"),
            });
            text = text[1..];
        }
        Raw("\""u8);
    }

    private void Ascii(string text) => Encoding.ASCII.GetBytes(text, _body);

    private void Raw(ReadOnlySpan<byte> bytes) => _body.Write(bytes);

    // Returns the refusal of the value being written, named by its key path.
    private RefusedException Refused(string problem)
    {
        var path = new StringBuilder(_path[0].Key);
        foreach (Step step in _path.Skip(1))
        {
            if (step.Key is null)
            {
                path.Append(CultureInfo.InvariantCulture, $"[{step.Index}]");
            }
            else
            {
                LogText.AppendEscaped(path.Append('.'), step.Key, Contract.MaxKeyPathLength);
            }
        }
        return new RefusedException($"{LogText.Cut(path.ToString(), Contract.MaxKeyPathLength)} {problem}");
    }

    private static IEnumerable<char> Characters(char first, char last) => Enumerable.Range(first, last - first + 1).Select(code => (char)code);
}
