using System.Text;

namespace LexQ.Tests;

public sealed class LogTextTests
{
    [Fact]
    public void UnprintableCharactersInAKeyPath()
    {
        foreach ((string text, string escaped) in new[]
        {
            ("facts.items[3]", "facts.items[3]"),
            ("é€😀", "é€😀"),
            ("a\u00a0b", "a\u00a0b"),
            ("a\nb", "a\\u000ab"),
            ("\0\t\u007f\u0085", "\\u0000\\u0009\\u007f\\u0085"),
            // A right-to-left override, a zero width space, a soft hyphen, and a byte order mark.
            ("\u202e\u200b\u00ad\ufeff", "\\u202e\\u200b\\u00ad\\ufeff"),
            // A tag letter, which takes two UTF-16 code units.
            ("\udb40\udc41", "\\udb40\\udc41"),
            // A code point that Unicode never assigns.
            ("\ufdd0", "\\ufdd0"),
            ("\u2028\u2029", "\\u2028\\u2029"),
            ("😀\ud83d", "😀\\ud83d"),
            ("\ude00\ud83d", "\\ude00\\ud83d"),
        })
        {
            var line = new StringBuilder();
            LogText.AppendEscaped(line, text, 100);
            Assert.Equal(escaped, line.ToString());
        }
    }

    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("abcd", "abc...")]
    [InlineData("a😀", "a😀")]
    [InlineData("ab😀", "ab...")]
    [InlineData("😀😀", "😀...")]
    [InlineData("", "")]
    public void WhereATextIsCut(string text, string cut)
    {
        Assert.Equal(cut, LogText.Cut(text, 3));
        Assert.Equal(cut, LogText.OneLine(text, 3));
    }

    [Fact]
    public void UnprintableCharactersInAMessage()
    {
        foreach ((string text, int limit, string line) in new[]
        {
            (" a\r\n\u2028b\u202e c\0 ", 100, "a b  c"),
            ("\0\u00a0\u2003", 100, ""),
            ("a\ud800b", 100, "a b"),
            ("a\udb40\udc41b", 100, "a b"),
            ("abc   ", 3, "abc"),
            ("a" + new string(' ', 1000) + "b", 10, "a" + new string(' ', 9) + "..."),
            ("a" + string.Concat(Enumerable.Repeat("\0 ", 1000)) + "b", 10, "a" + new string(' ', 9) + "..."),
        })
        {
            Assert.Equal(line, LogText.OneLine(text, limit));
        }
    }
}
