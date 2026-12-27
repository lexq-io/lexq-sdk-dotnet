namespace LexQ.Tests;

public sealed class RetryTests
{
    private static TimeSpan? Read(string? value) => Retry.ReadRetryAfter(value, VirtualClock.Start);

    [Fact]
    public void ARetryAfterThatAsksForAWait()
    {
        foreach ((string value, TimeSpan wait) in new[]
        {
            ("0", TimeSpan.Zero),
            ("5", TimeSpan.FromSeconds(5)),
            (" 7\t", TimeSpan.FromSeconds(7)),
            ("007", TimeSpan.FromSeconds(7)),
            ("922337203685", TimeSpan.FromSeconds(922337203685)),
            ("922337203686", TimeSpan.MaxValue),
            (new string('9', 99), TimeSpan.MaxValue),
            ("Tue, 10 Nov 2026 00:00:05 GMT", TimeSpan.FromSeconds(5)),
            ("Tuesday, 10-Nov-26 00:00:05 GMT", TimeSpan.FromSeconds(5)),
            ("Tue Nov 10 00:00:05 2026", TimeSpan.FromSeconds(5)),
            ("Tue Nov  1 00:00:05 2026", TimeSpan.Zero),
            ("Fri, 11 Dec 2026 01:02:03 GMT", new TimeSpan(31, 1, 2, 3)),
            ("Mon, 01 Jan 0001 00:00:00 GMT", TimeSpan.Zero),
            ("Thu, 01 Jan 1970 00:00:00 GMT", TimeSpan.Zero),
            // The name of a day is not compared with the date.
            ("Mon, 10 Nov 2026 00:00:05 GMT", TimeSpan.FromSeconds(5)),
            // A leap second.
            ("Tue, 10 Nov 2026 00:00:60 GMT", TimeSpan.FromSeconds(60)),
            ("Fri, 31 Dec 9999 23:59:60 GMT", new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero) - VirtualClock.Start + TimeSpan.FromSeconds(1)),
            // A year of two digits is one of this century, unless the date is then more than 50 years ahead.
            ("Tuesday, 10-Nov-76 00:00:00 GMT", new DateTimeOffset(2076, 11, 10, 0, 0, 0, TimeSpan.Zero) - VirtualClock.Start),
            ("Tuesday, 10-Nov-76 00:00:01 GMT", TimeSpan.Zero),
            ("Monday, 09-Nov-76 23:59:60 GMT", new DateTimeOffset(2076, 11, 10, 0, 0, 0, TimeSpan.Zero) - VirtualClock.Start),
            ("Sunday, 01-Nov-26 00:00:00 GMT", TimeSpan.Zero),
            ("Saturday, 01-Jan-00 00:00:00 GMT", TimeSpan.Zero),
        })
        {
            Assert.Equal(wait, Read(value));
        }
    }

    [Fact]
    public void ARetryAfterOfAnotherForm()
    {
        foreach (string? value in new[]
        {
            null, "", " ", "-1", "+1", "1.5", "5s", "soon", "\u0665", "1 2",
            "Tue, 10 Nov 2026 24:00:00 GMT", "Tue, 10 Nov 2026 00:60:00 GMT", "Tue, 10 Nov 2026 00:00:61 GMT", "Tue, 31 Nov 2026 00:00:00 GMT",
            "Tue, 29 Feb 2026 00:00:00 GMT", "Tue, 00 Nov 2026 00:00:00 GMT", "Sat, 01 Jan 0000 00:00:00 GMT", "Tue, 10 Nov 2026 00:00:05 UTC", "tue, 10 Nov 2026 00:00:05 GMT",
            "Tue, 10 Nov 2026 00:00:05 +0000", "Tue, 10 Nov 26 00:00:05 GMT", "10 Nov 2026 00:00:05 GMT", "Tue, 10 Nov 2026 00:00:05 GMT.", "Tue, 10 Nov 2026 00:00:05.5 GMT",
            "Tue, 10 Nov 2026 00:00:05 GMT\n", "Tue, 1\u0660 Nov 2026 00:00:05 GMT",
        })
        {
            Assert.Null(Read(value));
        }
    }

    [Fact]
    public void ARandomWaitCoversItsRange()
    {
        var random = new Random(1);
        TimeSpan[] drawn = [.. Enumerable.Range(0, 10_000).Select(_ => new WaitRange(50, 100).Draw(random))];
        Assert.All(drawn, wait => Assert.InRange(wait, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)));
        Assert.InRange(drawn.Min(), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50.1));
        Assert.InRange(drawn.Max(), TimeSpan.FromMilliseconds(99.9), TimeSpan.FromMilliseconds(100));
        Assert.Equal(TimeSpan.FromMilliseconds(7), new WaitRange(7, 7).Draw(random));
    }
}
