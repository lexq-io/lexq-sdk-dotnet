using System.Globalization;
using System.IO.Pipelines;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LexQ.Tests;

public sealed class LexqDecimalTests
{
    [Fact]
    public void ItKeepsTheTextItWasMadeFrom()
    {
        foreach (string text in new[] { "0", "-0", "1.50", "1e5", "1E+400", "-0.00", "1e-0", new string('9', 100) })
        {
            Assert.Equal(text, LexqDecimal.Parse(text).ToString());
        }
        Assert.Equal("0", default(LexqDecimal).ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("01")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("+1")]
    [InlineData("1e")]
    [InlineData("1,5")]
    [InlineData("NaN")]
    [InlineData("0x1")]
    [InlineData("\u0661")]
    public void ATextThatIsNotAJsonNumber(string text)
    {
        Assert.Throws<FormatException>(() => LexqDecimal.Parse(text));
        Assert.False(LexqDecimal.TryParse(text, out LexqDecimal number));
        Assert.Equal(default, number);
    }

    [Fact]
    public void ATextThatIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => LexqDecimal.Parse(null!));
        Assert.False(LexqDecimal.TryParse(null, out _));
    }

    [Fact]
    public void ItComparesByValue()
    {
        // Each row holds one value, and the rows go from the least to the greatest.
        string[][] rows =
        [
            ["-1e99999999999999999999", "-10e99999999999999999998"],
            ["-1e9"],
            ["-20.5", "-20.50", "-2.05e1"],
            ["-20"],
            ["-0.001", "-1e-3"],
            ["-1e-99999999999999999999"],
            ["0", "-0", "0.00", "0e5", "-0E-7", "0.0e99999999999999999999"],
            ["1e-99999999999999999999", "0.1e-99999999999999999998"],
            ["0.0099"],
            ["0.01", "1e-2", "0.0100", "0.001e1"],
            ["0.1"],
            ["1", "1.0", "1e0", "10e-1", "0.1e1"],
            ["1.0000000000000000000000000000000000000000001"],
            ["2"],
            ["10", "1e1", "10.0"],
            ["12"],
            ["19.99"],
            ["20", "20.0", "2E+1"],
            ["100"],
            ["1e400", "10e399"],
            ["1e99999999999999999999"],
        ];
        for (int left = 0; left < rows.Length; left++)
        {
            for (int right = 0; right < rows.Length; right++)
            {
                foreach (LexqDecimal a in rows[left].Select(LexqDecimal.Parse))
                {
                    foreach (LexqDecimal b in rows[right].Select(LexqDecimal.Parse))
                    {
                        Assert.Equal(left.CompareTo(right), a.CompareTo(b));
                        Assert.Equal(left.CompareTo(right), a.CompareTo((object)b));
                        Assert.Equal((left == right, left != right), (a == b, a != b));
                        Assert.Equal((left < right, left <= right), (a < b, a <= b));
                        Assert.Equal((left > right, left >= right), (a > b, a >= b));
                        Assert.Equal((left == right, left == right), (a.Equals(b), a.Equals((object)b)));
                        Assert.True(left != right || a.GetHashCode() == b.GetHashCode());
                    }
                }
            }
        }
        Assert.Equal(1, LexqDecimal.Parse("-5").CompareTo(null));
        Assert.Throws<ArgumentException>(() => LexqDecimal.Parse("1").CompareTo((object)1));
        Assert.False(LexqDecimal.Parse("1").Equals((object)1));
        Assert.False(LexqDecimal.Parse("1").Equals(null));
        Assert.Equal(new LexqDecimal[] { 1, 2, 3 }, new LexqDecimal[] { 3, 1, 2 }.Order());
    }

    [Fact]
    public void WhatConvertsToIt()
    {
        LexqDecimal[] numbers = [int.MinValue, long.MinValue, (short)-1, (byte)1, (sbyte)-1, (ushort)1, uint.MaxValue, ulong.MaxValue, BigInteger.Pow(10, 60), 1.50m, -0.0000001m, decimal.MinValue];
        Assert.Equal(
            ["-2147483648", "-9223372036854775808", "-1", "1", "-1", "1", "4294967295", "18446744073709551615", "1" + new string('0', 60), "1.50", "-0.0000001", "-79228162514264337593543950335"],
            numbers.Select(number => number.ToString()));
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("0.00", "0.00")]
    [InlineData("-0.0", "0.0")]
    [InlineData("0e5", "0")]
    [InlineData("0e-99999999999999999999", "0.0000000000000000000000000000")]
    [InlineData("1.50", "1.50")]
    [InlineData("-1.50", "-1.50")]
    [InlineData("150e-2", "1.50")]
    [InlineData("0.05", "0.05")]
    [InlineData("1E+3", "1000")]
    [InlineData("1.5e1", "15")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("-7.9228162514264337593543950335", "-7.9228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    [InlineData("1.00000000000000000000000000000000", "1")]
    [InlineData("79228162514264337593543950335.0", "79228162514264337593543950335")]
    [InlineData("1e28", "10000000000000000000000000000")]
    [InlineData("0.10000000000000000000000000000000000", "0.1")]
    public void WhatADecimalHolds(string text, string converted) =>
        Assert.Equal(converted, ((decimal)LexqDecimal.Parse(text)).ToString(CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("79228162514264337593543950336")]
    [InlineData("-1e29")]
    [InlineData("1e400")]
    [InlineData("1e99999999999999999999")]
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("1e-99999999999999999999")]
    [InlineData("12345678901234567890.12345678901")]
    [InlineData("1234567890123456789012345678901234.567890")]
    public void WhatADecimalDoesNotHold(string text) => Assert.Throws<OverflowException>(() => (decimal)LexqDecimal.Parse(text));

    [Fact]
    public void WholeNumbersOf64Bits()
    {
        foreach ((string text, long whole) in new[]
        {
            ("0", 0), ("-0", 0), ("0.00", 0), ("0e999999999", 0), ("3", 3), ("3.0", 3), ("3.00e0", 3), ("3e2", 300), ("300e-2", 3), ("0.003e3", 3), ("-12.50e1", -125),
            ("9223372036854775807", long.MaxValue), ("-9223372036854775808", long.MinValue), ("9.223372036854775807e18", long.MaxValue), ("1000000000000000000", 1000000000000000000),
            ("0.0000000000000000000000001e25", 1), ("1" + new string('0', 5000) + "e-5000", 1),
        })
        {
            Assert.Equal(whole, LexqDecimal.Parse(text).ToInt64());
        }
        foreach (string text in new[] { "0.5", "1e-1", "12.34e1", "9223372036854775808", "-9223372036854775809", "1e19", "1e999999999", "1e-999999999", "1e99999999999999999999", "1e-99999999999999999999" })
        {
            Assert.Null(LexqDecimal.Parse(text).ToInt64());
        }
    }

    [Fact]
    public void SystemTextJsonWritesItAsANumber()
    {
        LexqDecimal[] numbers = [LexqDecimal.Parse("1.50"), LexqDecimal.Parse("1E+400"), default];
        Assert.Equal("[1.50,1E+400,0]", JsonSerializer.Serialize(numbers));
        Assert.Equal(["1.50", "1E+400", "0"], JsonSerializer.Deserialize<LexqDecimal[]>("[1.50,1E+400,0]")!.Select(number => number.ToString()));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LexqDecimal>("\"1.50\""));
    }

    [Fact]
    public void SoDoesCodeThatItsSourceGeneratorWrote()
    {
        Order order = new(LexqDecimal.Parse("1.50"));
        Assert.Equal("""{"Amount":1.50}""", JsonSerializer.Serialize(order, GeneratedJson.Default.Order));
        Assert.Equal("1.50", JsonSerializer.Deserialize("""{"Amount":1.50}""", GeneratedJson.Default.Order)!.Amount.ToString());
    }

    [Fact]
    public async Task SystemTextJsonReadsOneThatArrivesInPieces()
    {
        string number = new('7', 10_000);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes($"[{number}]"));
        // The pieces stay apart, as they do when ASP.NET Core reads the body of a request.
        var pieces = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 100, minimumReadSize: 1));
        LexqDecimal[]? read = await JsonSerializer.DeserializeAsync<LexqDecimal[]>(pieces);
        Assert.Equal(number, read!.Single().ToString());
    }

    [Fact]
    public async Task ANumberThatIsReadHasAtMost10000Characters()
    {
        string longest = "1e" + new string('9', 9_998);
        Assert.Equal(longest, LexqDecimal.Parse(longest).ToString());
        Assert.Equal(longest, JsonSerializer.Deserialize<LexqDecimal>(longest).ToString());
        string longer = longest + "9";
        Assert.Throws<FormatException>(() => LexqDecimal.Parse(longer));
        Assert.False(LexqDecimal.TryParse(longer, out _));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LexqDecimal>(longer));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(longer));
        var pieces = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 100, minimumReadSize: 1));
        await Assert.ThrowsAsync<JsonException>(async () => await JsonSerializer.DeserializeAsync<LexqDecimal>(pieces));
    }
}

internal sealed record Order(LexqDecimal Amount);

// Besides the order, it names the types of a decision's Data that CONTRACT.md lists.
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyList<object?>))]
[JsonSerializable(typeof(LexqDecimal))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(long))]
internal sealed partial class GeneratedJson : JsonSerializerContext;
