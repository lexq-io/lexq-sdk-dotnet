using System.Globalization;
using System.Text;

namespace LexQ;

/// <summary>
/// Makes text that the client did not write, such as LexQ's message or a key of the facts, fit for
/// one line of a log.
/// </summary>
internal static class LogText
{
    /// <summary>
    /// Returns the text with each run of unprintable characters made one space, the spaces at either
    /// end removed, and the rest cut as <see cref="Cut"/> does. It stops reading once it knows that
    /// the text runs past the limit.
    /// </summary>
    internal static string OneLine(string text, int maxUnits)
    {
        var line = new StringBuilder();
        // Spaces wait here until another character follows them, so that none is left at the end.
        var waiting = new StringBuilder();
        bool inRun = false;
        for (int at = 0, size; at < text.Length; at += size)
        {
            UnicodeCategory category = CategoryAt(text, at, out size);
            if (IsUnprintable(category))
            {
                if (!inRun)
                {
                    Wait(" ");
                }
                inRun = true;
                continue;
            }
            inRun = false;
            ReadOnlySpan<char> character = text.AsSpan(at, size);
            if (category == UnicodeCategory.SpaceSeparator)
            {
                Wait(character);
                continue;
            }
            if (line.Length + waiting.Length + size > maxUnits)
            {
                line.Append(waiting);
                return Cut(line.Append(character).ToString(), maxUnits);
            }
            line.Append(waiting).Append(character);
            waiting.Clear();
        }
        return line.ToString();

        void Wait(ReadOnlySpan<char> space)
        {
            // More spaces than the limit holds would be cut anyway, so no more are kept.
            if (line.Length > 0 && waiting.Length <= maxUnits)
            {
                waiting.Append(space);
            }
        }
    }

    /// <summary>
    /// Appends the text with each unprintable character written as a \uXXXX escape, one for each
    /// UTF-16 code unit. It stops once more than <paramref name="maxUnits"/> code units are written,
    /// because what follows would be cut anyway.
    /// </summary>
    internal static void AppendEscaped(StringBuilder line, string text, int maxUnits)
    {
        for (int at = 0, size; at < text.Length && line.Length <= maxUnits; at += size)
        {
            if (!IsUnprintable(CategoryAt(text, at, out size)))
            {
                line.Append(text, at, size);
                continue;
            }
            foreach (char unit in text.AsSpan(at, size))
            {
                line.Append(CultureInfo.InvariantCulture, $"\\u{(int)unit:x4}");
            }
        }
    }

    /// <summary>
    /// Returns the text cut to at most <paramref name="maxUnits"/> UTF-16 code units, with ... where
    /// it was cut. A cut never splits a surrogate pair, and the ... is not counted.
    /// </summary>
    internal static string Cut(string text, int maxUnits)
    {
        if (text.Length <= maxUnits)
        {
            return text;
        }
        int end = char.IsSurrogatePair(text, maxUnits - 1) ? maxUnits - 1 : maxUnits;
        return string.Concat(text.AsSpan(0, end), "...");
    }

    /// <summary>Says whether every character of the text is printable ASCII, a space included.</summary>
    internal static bool IsPrintableAscii(string text) => !text.AsSpan().ContainsAnyExceptInRange(' ', '~');

    // A character that would break the line it is on or change how the line reads: a control character
    // (Cc) such as a line feed, a format character (Cf) such as a right-to-left override, half of a
    // surrogate pair (Cs), or a line or paragraph separator (Zl and Zp). A code point that this version
    // of .NET does not assign (Cn) counts too, because a later version of Unicode can make it a format
    // character.
    private static bool IsUnprintable(UnicodeCategory category) => category is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or
        UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned;

    // The category of the character at an index, and how many UTF-16 code units it takes.
    private static UnicodeCategory CategoryAt(string text, int at, out int size)
    {
        size = at + 1 < text.Length && char.IsSurrogatePair(text[at], text[at + 1]) ? 2 : 1;
        return size == 2
            ? CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(text[at], text[at + 1]))
            : CharUnicodeInfo.GetUnicodeCategory(text[at]);
    }
}
