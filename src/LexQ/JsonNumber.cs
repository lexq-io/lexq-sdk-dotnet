using System.Numerics;

namespace LexQ;

/// <summary>Finds a number as JSON writes it in a text of characters or of UTF-8 bytes.</summary>
internal static class JsonNumber
{
    /// <summary>
    /// Returns how many characters at the start of the text form a JSON number, or 0 when the text
    /// does not start with one.
    /// </summary>
    internal static int Length<T>(ReadOnlySpan<T> text) where T : unmanaged, IBinaryInteger<T>
    {
        int at = Is(text, 0, '-') ? 1 : 0;
        int whole = DigitsEnd(text, at);
        if (whole == at || (Is(text, at, '0') && whole > at + 1))
        {
            return 0;
        }
        at = whole;
        if (Is(text, at, '.'))
        {
            int fraction = DigitsEnd(text, at + 1);
            if (fraction == at + 1)
            {
                return 0;
            }
            at = fraction;
        }
        if (Is(text, at, 'e') || Is(text, at, 'E'))
        {
            int start = Is(text, at + 1, '+') || Is(text, at + 1, '-') ? at + 2 : at + 1;
            int exponent = DigitsEnd(text, start);
            if (exponent == start)
            {
                return 0;
            }
            at = exponent;
        }
        return at;
    }

    private static bool Is<T>(ReadOnlySpan<T> text, int at, char character) where T : unmanaged, IBinaryInteger<T> =>
        at < text.Length && text[at] == T.CreateTruncating(character);

    // The index of the first character from an index on that is not an ASCII digit.
    private static int DigitsEnd<T>(ReadOnlySpan<T> text, int at) where T : unmanaged, IBinaryInteger<T>
    {
        while (at < text.Length && text[at] >= T.CreateTruncating('0') && text[at] <= T.CreateTruncating('9'))
        {
            at++;
        }
        return at;
    }
}
