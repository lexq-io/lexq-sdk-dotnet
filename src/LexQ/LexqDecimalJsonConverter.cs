using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LexQ;

/// <summary>
/// Writes a <see cref="LexqDecimal"/> as a JSON number and reads it back with every digit.
/// System.Text.Json uses it for every value of that type, so your code need not name it. A dictionary
/// that has such numbers as its keys is not supported.
/// </summary>
public sealed class LexqDecimalJsonConverter : JsonConverter<LexqDecimal>
{
    /// <inheritdoc/>
    public override LexqDecimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        long length = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        return reader.TokenType == JsonTokenType.Number && length <= LexqDecimal.MostCharacters
            ? LexqDecimal.FromJson(Encoding.ASCII.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan))
            : throw new JsonException();
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, LexqDecimal value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteRawValue(value.ToString(), skipInputValidation: true);
    }
}
