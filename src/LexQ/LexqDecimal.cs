using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;

namespace LexQ;

/// <summary>
/// An exact decimal number. It keeps the text it was made from, so <c>1.50</c> stays <c>1.50</c>, and
/// it compares by value, so <c>20</c> equals <c>20.0</c>.
/// </summary>
/// <remarks>
/// Every number in the facts, the contexts, and the traces of a <see cref="Decision"/> is one of
/// these. To calculate with one, convert it to <see cref="decimal"/>. To send an amount with more
/// digits than a <see cref="decimal"/> holds, make one with <see cref="Parse"/>. System.Text.Json
/// reads and writes one as a JSON number, and reads one of at most 10,000 characters.
/// </remarks>
[JsonConverter(typeof(LexqDecimalJsonConverter))]
public readonly struct LexqDecimal : IEquatable<LexqDecimal>, IComparable<LexqDecimal>, IComparable
{
    // The most digits a decimal holds, and how many of them can follow its decimal point.
    private const int MostDigits = 29, LargestScale = 28;

    // The most characters of a number that is read from a text. The time to compare two exponents grows
    // faster than their length.
    internal const int MostCharacters = Contract.MaxResponseNumberLength;

    // Null in default(LexqDecimal), which is zero.
    private readonly string? _text;

    private LexqDecimal(string text) => _text = text;

    /// <summary>Returns the number that a text holds.</summary>
    /// <param name="text">
    /// A number as JSON writes it, such as <c>1.50</c>, <c>-3</c>, or <c>1E+400</c>, of at most 10,000
    /// characters.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    /// <exception cref="FormatException"><paramref name="text"/> is not such a number.</exception>
    public static LexqDecimal Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out LexqDecimal number) ? number : throw new FormatException("The text is not a number as JSON writes it, or it is longer than 10,000 characters");
    }

    /// <summary>Reads the number that a text holds, and says whether it holds one.</summary>
    /// <param name="text">
    /// A number as JSON writes it, such as <c>1.50</c>, <c>-3</c>, or <c>1E+400</c>, of at most 10,000
    /// characters.
    /// </param>
    /// <param name="number">The number, or zero when the text does not hold one.</param>
    public static bool TryParse([NotNullWhen(true)] string? text, out LexqDecimal number)
    {
        bool holdsOne = text is { Length: > 0 and <= MostCharacters } && JsonNumber.Length<char>(text) == text.Length;
        number = holdsOne ? new LexqDecimal(text!) : default;
        return holdsOne;
    }

    /// <summary>Returns the number that holds a text already known to be a JSON number.</summary>
    internal static LexqDecimal FromJson(string text) => new(text);

    /// <summary>Returns the text the number was made from.</summary>
    public override string ToString() => _text ?? "0";

    /// <summary>Says whether two numbers have the same value, whatever their texts.</summary>
    public bool Equals(LexqDecimal other) => CompareTo(other) == 0;

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is LexqDecimal other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var parts = new Parts(ToString());
        return HashCode.Combine(parts.Sign, parts.Digits, parts.Point);
    }

    /// <summary>Compares the values of two numbers, whatever their texts.</summary>
    public int CompareTo(LexqDecimal other)
    {
        if (ToString() == other.ToString())
        {
            return 0;
        }
        var left = new Parts(ToString());
        var right = new Parts(other.ToString());
        if (left.Sign != right.Sign)
        {
            return left.Sign.CompareTo(right.Sign);
        }
        int magnitude = left.Point.CompareTo(right.Point);
        if (magnitude == 0)
        {
            magnitude = Math.Sign(string.CompareOrdinal(left.Digits, right.Digits));
        }
        return left.Sign * magnitude;
    }

    /// <inheritdoc/>
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        LexqDecimal other => CompareTo(other),
        _ => throw new ArgumentException($"The object is not a {nameof(LexqDecimal)}", nameof(obj)),
    };

    /// <summary>Says whether two numbers have the same value.</summary>
    public static bool operator ==(LexqDecimal left, LexqDecimal right) => left.Equals(right);

    /// <summary>Says whether two numbers have different values.</summary>
    public static bool operator !=(LexqDecimal left, LexqDecimal right) => !left.Equals(right);

    /// <summary>Says whether the left number is less than the right one.</summary>
    public static bool operator <(LexqDecimal left, LexqDecimal right) => left.CompareTo(right) < 0;

    /// <summary>Says whether the left number is greater than the right one.</summary>
    public static bool operator >(LexqDecimal left, LexqDecimal right) => left.CompareTo(right) > 0;

    /// <summary>Says whether the left number is less than the right one or has the same value.</summary>
    public static bool operator <=(LexqDecimal left, LexqDecimal right) => left.CompareTo(right) <= 0;

    /// <summary>Says whether the left number is greater than the right one or has the same value.</summary>
    public static bool operator >=(LexqDecimal left, LexqDecimal right) => left.CompareTo(right) >= 0;

    /// <summary>Converts a <see cref="decimal"/>, keeping its scale.</summary>
    public static implicit operator LexqDecimal(decimal value) => new(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Converts an <see cref="int"/>.</summary>
    public static implicit operator LexqDecimal(int value) => Whole(value);

    /// <summary>Converts a <see cref="long"/>.</summary>
    public static implicit operator LexqDecimal(long value) => Whole(value);

    /// <summary>Converts a <see cref="short"/>.</summary>
    public static implicit operator LexqDecimal(short value) => Whole(value);

    /// <summary>Converts a <see cref="byte"/>.</summary>
    public static implicit operator LexqDecimal(byte value) => Whole(value);

    /// <summary>Converts an <see cref="sbyte"/>.</summary>
    public static implicit operator LexqDecimal(sbyte value) => Whole(value);

    /// <summary>Converts a <see cref="ushort"/>.</summary>
    public static implicit operator LexqDecimal(ushort value) => Whole(value);

    /// <summary>Converts a <see cref="uint"/>.</summary>
    public static implicit operator LexqDecimal(uint value) => Whole(value);

    /// <summary>Converts a <see cref="ulong"/>.</summary>
    public static implicit operator LexqDecimal(ulong value) => Whole(value);

    /// <summary>Converts a <see cref="BigInteger"/>.</summary>
    public static implicit operator LexqDecimal(BigInteger value) => Whole(value);

    /// <summary>
    /// Converts to a <see cref="decimal"/> of the same value. When the number, written without an
    /// exponent, has at most 28 digits after its decimal point, the <see cref="decimal"/> has as many,
    /// unless it cannot hold that many digits.
    /// </summary>
    /// <exception cref="OverflowException">A <see cref="decimal"/> cannot hold the value exactly.</exception>
    public static explicit operator decimal(LexqDecimal value)
    {
        var parts = new Parts(value.ToString());
        if (parts.Sign == 0)
        {
            return new decimal(0, 0, 0, false, (byte)BigInteger.Clamp(parts.Scale, 0, LargestScale));
        }
        // The digits as the text writes them, or else without the zeros at their end.
        return TryDecimal(parts.Sign, parts.WrittenDigits, parts.Scale, out decimal number)
            || TryDecimal(parts.Sign, parts.Digits, parts.Scale - (parts.WrittenDigits.Length - parts.Digits.Length), out number)
            ? number
            : throw new OverflowException("A decimal cannot hold the number exactly");
    }

    /// <summary>
    /// Returns the value when it is whole and fits in 64 bits, as that of 3, 3.0, or 3e2 does, and
    /// null otherwise.
    /// </summary>
    internal long? ToInt64()
    {
        var parts = new Parts(ToString());
        // A long has at most 19 digits. No zero is written out before the number is known to fit.
        if (parts.Point < parts.Digits.Length || parts.Point > 19)
        {
            return null;
        }
        string digits = "0" + parts.Digits.PadRight((int)parts.Point, '0');
        return long.TryParse(parts.Sign < 0 ? "-" + digits : digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole) ? whole : null;
    }

    private static LexqDecimal Whole<T>(T value) where T : IBinaryInteger<T> => new(value.ToString("D", CultureInfo.InvariantCulture));

    // Makes the decimal with these digits, of which scale follow the decimal point. A number such as
    // 1E+3 has a negative scale and gets zeros after its digits.
    private static bool TryDecimal(int sign, string digits, BigInteger scale, out decimal number)
    {
        number = 0;
        BigInteger zeros = BigInteger.Max(-scale, 0);
        if (scale > LargestScale || digits.Length + zeros > MostDigits)
        {
            return false;
        }
        var whole = UInt128.Parse(digits.PadRight(digits.Length + (int)zeros, '0'), NumberStyles.None, CultureInfo.InvariantCulture);
        if (whole >> 96 != 0)
        {
            return false;
        }
        number = new decimal((int)(uint)whole, (int)(uint)(whole >> 32), (int)(uint)(whole >> 64), sign < 0, (byte)BigInteger.Max(scale, 0));
        return true;
    }

    /// <summary>
    /// A number taken apart, so that two of them can be compared without writing an exponent out as
    /// zeros. An exponent can be longer than any integer type holds.
    /// </summary>
    private readonly struct Parts
    {
        internal readonly int Sign;
        // The digits as the text writes them, without the zeros in front.
        internal readonly string WrittenDigits;
        // How many of the written digits follow the decimal point: 2 in 1.50, and -3 in 1E+3.
        internal readonly BigInteger Scale;
        // The written digits without the zeros at the end. Zero has none.
        internal readonly string Digits;
        // How many digits stand in front of the decimal point: 2 in 12.5, and -1 in 0.05. The value is
        // Sign x 0.Digits x 10^Point.
        internal readonly BigInteger Point;

        internal Parts(string text)
        {
            ReadOnlySpan<char> magnitude = text.AsSpan().TrimStart('-');
            int e = magnitude.IndexOfAny('e', 'E');
            ReadOnlySpan<char> mantissa = e < 0 ? magnitude : magnitude[..e];
            int dot = mantissa.IndexOf('.');
            int whole = dot < 0 ? mantissa.Length : dot;
            string all = dot < 0 ? mantissa.ToString() : string.Concat(mantissa[..dot], mantissa[(dot + 1)..]);
            BigInteger exponent = e < 0 ? 0 : BigInteger.Parse(magnitude[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            WrittenDigits = all.TrimStart('0');
            Scale = all.Length - whole - exponent;
            Digits = WrittenDigits.TrimEnd('0');
            Sign = Digits.Length == 0 ? 0 : text[0] == '-' ? -1 : 1;
            Point = Sign == 0 ? 0 : WrittenDigits.Length - Scale;
        }
    }
}
