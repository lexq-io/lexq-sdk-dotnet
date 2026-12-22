using System.Globalization;
using System.Text.RegularExpressions;

namespace LexQ;

/// <summary>
/// The bounds of a random wait, in milliseconds. Being random, the wait keeps clients that failed at
/// the same moment from trying again at the same moment.
/// </summary>
internal readonly record struct WaitRange(int Shortest, int Longest)
{
    internal TimeSpan Draw(Random random) =>
        TimeSpan.FromTicks(random.NextInt64(Shortest * TimeSpan.TicksPerMillisecond, (Longest * TimeSpan.TicksPerMillisecond) + 1));
}

/// <summary>The retry table of the specification.</summary>
internal static partial class Retry
{
    // The error codes that the table names. The client branches on these and no others, and a code wins
    // over the status it came with.
    internal const string KeyInUse = "I-002";
    internal const string KeySpent = "I-001";
    internal const string QuotaExceeded = "B-008";
    internal const string ActionFailed = "P-003";

    /// <summary>
    /// Says whether LexQ may have run the decision of a failed attempt: the attempt timed out, its
    /// connection failed, or it got a 502 or 504 whose code the table does not name. A call sends such
    /// an attempt again only once.
    /// </summary>
    internal static bool MayHaveRun(Attempt failed) =>
        failed.Outcome != Outcome.Response || (failed.Status is 502 or 504 && failed.ErrorCode is not (KeyInUse or KeySpent or QuotaExceeded or ActionFailed));

    /// <summary>
    /// Returns how long to wait before the next attempt, or null when the failed attempt is not sent
    /// again.
    /// </summary>
    /// <param name="failed">The attempt that failed.</param>
    /// <param name="attempts">How many attempts the call has made.</param>
    /// <param name="resent">Whether the call has used its one retry of an attempt that LexQ may have run.</param>
    /// <param name="retryAfter">The Retry-After header of the answer.</param>
    /// <param name="now">What time it is.</param>
    /// <param name="random">What the waits are drawn from.</param>
    internal static TimeSpan? Wait(Attempt failed, int attempts, bool resent, string? retryAfter, DateTimeOffset now, Random random)
    {
        if (MayHaveRun(failed))
        {
            return resent ? null : Contract.Backoff[attempts - 1].Draw(random);
        }
        return failed switch
        {
            { ErrorCode: KeyInUse } => Contract.KeyInUseWait.Draw(random),
            { ErrorCode: KeySpent or QuotaExceeded or ActionFailed } => null,
            { Status: 503 } => Contract.Backoff[attempts - 1].Draw(random),
            { Status: 429 } => ReadRetryAfter(retryAfter, now) ?? Contract.RateLimitWait.Draw(random),
            _ => null,
        };
    }

    /// <summary>
    /// Returns the wait that a Retry-After value asks for, or null when the value is neither a whole
    /// number of seconds nor an HTTP date. A date in the past asks for no wait.
    /// </summary>
    internal static TimeSpan? ReadRetryAfter(string? value, DateTimeOffset now)
    {
        value = value?.Trim(' ', '\t');
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        if (value.All(char.IsAsciiDigit))
        {
            // More seconds than a TimeSpan holds are longer than any deadline.
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds <= TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.MaxValue;
        }
        return UntilHttpDate(value, now);
    }

    private const string Month = "(?<month>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)";
    private const string Clock = "(?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})";
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    // The three forms of a date that RFC 9110 has a recipient accept. DateTimeOffset.ParseExact takes no
    // leap second, and it reads a year of two digits by a rule other than RFC 9110's.

    // Sun, 06 Nov 1994 08:49:37 GMT
    [GeneratedRegex(@"\A(Mon|Tue|Wed|Thu|Fri|Sat|Sun), (?<day>[0-9]{2}) " + Month + " (?<year>[0-9]{4}) " + Clock + @" GMT\z", Options)]
    private static partial Regex ImfFixdate { get; }

    // Sunday, 06-Nov-94 08:49:37 GMT
    [GeneratedRegex(@"\A(Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday), (?<day>[0-9]{2})-" + Month + "-(?<year>[0-9]{2}) " + Clock + @" GMT\z", Options)]
    private static partial Regex Rfc850Date { get; }

    // Sun Nov  6 08:49:37 1994
    [GeneratedRegex(@"\A(Mon|Tue|Wed|Thu|Fri|Sat|Sun) " + Month + " (?<day>[0-9]{2}| [0-9]) " + Clock + @" (?<year>[0-9]{4})\z", Options)]
    private static partial Regex AsctimeDate { get; }

    // Returns how long it is until an HTTP date, which is no time for one in the past, or null when the
    // value is not one.
    private static TimeSpan? UntilHttpDate(string value, DateTimeOffset now)
    {
        Match? date = new[] { ImfFixdate, Rfc850Date, AsctimeDate }.Select(form => form.Match(value)).FirstOrDefault(match => match.Success);
        if (date is null)
        {
            return null;
        }
        // The forms allow only digits, or a space and a digit.
        int Number(string part) => int.Parse(date.Groups[part].ValueSpan, NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture);
        int year = Number("year"), day = Number("day"), hour = Number("hour"), minute = Number("minute"), second = Number("second");
        int month = ("JanFebMarAprMayJunJulAugSepOctNovDec".IndexOf(date.Groups["month"].Value, StringComparison.Ordinal) / 3) + 1;
        bool isShortYear = date.Groups["year"].Length == 2;
        if (isShortYear)
        {
            year += now.UtcDateTime.Year / 100 * 100;
        }
        // The second 60 is a leap second.
        if (year < 1 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 60)
        {
            return null;
        }
        TimeSpan wait = new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero) - now + TimeSpan.FromSeconds(second);
        // A date with a year of two digits that would be more than 50 years ahead is one of the last
        // century.
        bool isPast = wait < TimeSpan.Zero || (isShortYear && wait > now.AddYears(50) - now);
        return isPast ? TimeSpan.Zero : wait;
    }
}
