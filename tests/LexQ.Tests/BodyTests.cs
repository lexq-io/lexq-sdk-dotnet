using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Dynamic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LexQ.Tests;

public sealed class BodyTests
{
    /// <summary>Returns the bytes that a fact named v goes out as.</summary>
    private static string Write(object? value)
    {
        string body = Encoding.UTF8.GetString(BodyWriter.Write(new Dictionary<string, object?> { ["v"] = value }, null).Span);
        Assert.StartsWith("""{"facts":{"v":""", body, StringComparison.Ordinal);
        Assert.EndsWith("}}", body, StringComparison.Ordinal);
        return body["""{"facts":{"v":""".Length..^2];
    }

    private static string Refuse(object? value, string name = "v") =>
        Assert.Throws<RefusedException>(() => BodyWriter.Write(new Dictionary<string, object?> { [name] = value }, null)).Message;

    private static object Nested(int levels, Func<object?, object> wrap) => Enumerable.Range(1, levels - 1).Aggregate(wrap(null), (inner, _) => wrap(inner));

    private static object InList(object? value) => new object?[] { value };

    private static object InObject(object? value) => new Dictionary<string, object?> { ["a"] = value };

    [Fact]
    public void WhatGoesOut()
    {
        var shared = new List<int> { 1 };
        foreach ((object? value, string text) in new (object?, string)[]
        {
            (null, "null"),
            (new[] { true, false }, "[true,false]"),
            (new object[] { -7, (sbyte)-8, (short)16, long.MinValue, (byte)8, (ushort)16, 32u, ulong.MaxValue, (nint)(-1), (nuint)1 }, "[-7,-8,16,-9223372036854775808,8,16,32,18446744073709551615,-1,1]"),
            (new object[] { Int128.MinValue, UInt128.MaxValue }, "[-170141183460469231731687303715884105728,340282366920938463463374607431768211455]"),
            (new sbyte[] { -1, 1 }, "[-1,1]"),
            (BigInteger.Pow(10, 400) + 1, "1" + new string('0', 399) + "1"),
            (new[] { 1.50m, 0.0000001m, -1.10m, decimal.MaxValue, 100m }, "[1.50,0.0000001,-1.10,79228162514264337593543950335,100]"),
            (new[] { 0.1, 100, 150000, 0.0001, 0.00001, 0.0000001, 1e16, 1e17, 123456789012345678, 2e23, 5e-324, double.MaxValue, -0.0 }, "[0.1,100,150000,0.0001,1E-05,1E-07,10000000000000000,1E+17,1.2345678901234568E+17,2E+23,5E-324,1.7976931348623157E+308,-0]"),
            (new[] { 0.1f, 16777216f, 1e8f, 1e9f, 1e-7f }, "[0.1,16777216,100000000,1E+09,1E-07]"),
            (new[] { "1.50", "1E+400", "-0.00", "1234567890123456789012345678901234.567890" }.Select(LexqDecimal.Parse).ToArray(), "[1.50,1E+400,-0.00,1234567890123456789012345678901234.567890]"),
            (default(LexqDecimal), "0"),
            (new object[] { shared, shared }, "[[1],[1]]"),
            (new List<object?> { 1, null, "a" }, """[1,null,"a"]"""),
            (ImmutableArray.Create(1, 2), "[1,2]"),
            (ImmutableList.Create("a"), """["a"]"""),
            (new ArraySegment<string>(["a", "b", "c"], 1, 1), """["b"]"""),
            (new List<int> { 1 }.AsReadOnly(), "[1]"),
            (Array.Empty<int>(), "[]"),
            (new Dictionary<string, object?>(), "{}"),
            (new Dictionary<string, int> { ["b"] = 2, ["a"] = 1 }, """{"b":2,"a":1}"""),
            (new SortedDictionary<string, string> { ["b"] = "2", ["a"] = "1" }, """{"a":"1","b":"2"}"""),
            (new OrderedDictionary<string, int> { ["b"] = 2, ["a"] = 1 }, """{"b":2,"a":1}"""),
            (new ConcurrentDictionary<string, object?> { ["a"] = 1 }, """{"a":1}"""),
            (new Dictionary<string, int> { ["a"] = 1 }.ToFrozenDictionary(), """{"a":1}"""),
            (ImmutableDictionary<string, object?>.Empty.Add("a", 1), """{"a":1}"""),
            (new Hashtable { ["a"] = 1 }, """{"a":1}"""),
            ("\"\\/\b\f\n\r\t\0\u001f\u007f", "\"\\\"\\\\/\\b\\f\\n\\r\\t\\u0000\\u001f\u007f\""),
            ("é€😀\u2028\u2029<>&'", "\"é€😀\u2028\u2029<>&'\""),
            ("a\ud800b\udfff", "\"a\\ud800b\\udfff\""),
            ("\udc00\ud800", "\"\\udc00\\ud800\""),
            ("\ud800\ud83d\ude00", "\"\\ud800😀\""),
            (new Dictionary<string, int> { ["k\ud800\n"] = 1 }, "{\"k\\ud800\\n\":1}"),
            // LexQ checks these limits, and the client leaves them to LexQ.
            (new int[1001], "[" + string.Concat(Enumerable.Repeat("0,", 1000)) + "0]"),
            (new string('a', 4097), "\"" + new string('a', 4097) + "\""),
            (new Dictionary<string, int> { [new string('k', 257)] = 1 }, "{\"" + new string('k', 257) + "\":1}"),
            (LexqDecimal.Parse(new string('1', 35) + "." + new string('1', 35)), new string('1', 35) + "." + new string('1', 35)),
            (Nested(30, InList), new string('[', 30) + "null" + new string(']', 30)),
            (Nested(30, InObject), string.Concat(Enumerable.Repeat("{\"a\":", 30)) + "null" + new string('}', 30)),
        })
        {
            Assert.Equal(text, Write(value));
        }
        dynamic expando = new ExpandoObject();
        expando.tier = "VIP";
        Assert.Equal("""{"tier":"VIP"}""", Write((object)expando));
    }

    [Fact]
    public void TheCallersCultureChangesNothing()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            // It writes 1.5 as 1,5 and -1 with another minus sign.
            CultureInfo.CurrentCulture = new CultureInfo("de-DE") { NumberFormat = { NegativeSign = "\u2212" } };
            Assert.Equal("[1.5,-1.5,1.5,-1,-1,1E-07,-1.50]", Write(new object[] { 1.5, -1.5f, 1.5m, -1, new BigInteger(-1), 1e-7, (LexqDecimal)(-1.50m) }));
            Assert.Equal(-1.5m, (decimal)LexqDecimal.Parse("-1.5"));
            Assert.Equal("facts.v[10] is NaN, which JSON cannot carry", Refuse(Enumerable.Repeat<object>(1, 10).Append(double.NaN).ToList()));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    private static JsonElement Element(string json) => JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 100 }).RootElement;

    [Fact]
    public void AJsonElementGoesOutAsItWasRead()
    {
        // The form in which ASP.NET Core gives a request body that is bound to a dictionary.
        foreach (string json in new[] { """{"b":[1.50,1E+400,-0,true,false,null,"é\ud800\n"],"a":{},"k\udc00":[]}""", "1.50", "\"\"", "null" })
        {
            Assert.Equal(json, Write(Element(json)));
        }
        Assert.Equal("""{"a":[1,"/"]}""", Write(Element(""" { "\u0061" : [ 1 , "\/" ] } """)));
        Assert.Equal("""[[1.0]]""", Write(new object[] { Element("[1.0]") }));

        Assert.Equal("facts.v is a JsonElement that holds no value", Refuse(default(JsonElement)));
        Assert.Equal("facts.v.b has the same key twice, which a JSON object should not hold", Refuse(Element("""{"b":{"a":1,"\u0061":2}}""")));
        Assert.Equal("facts.v.b[1] holds bytes that are not UTF-8, which JSON cannot carry", Refuse(JsonDocument.Parse(new byte[] { (byte)'{', (byte)'"', (byte)'b', (byte)'"', (byte)':', (byte)'[', (byte)'1', (byte)',', (byte)'"', 0xff, (byte)'"', (byte)']', (byte)'}' }).RootElement));
        const string Deep = " would nest the request body more than 32 levels deep";
        Assert.Equal(new string('[', 30) + new string(']', 30), Write(Element(new string('[', 30) + new string(']', 30))));
        Assert.Equal("facts.v" + string.Concat(Enumerable.Repeat("[0]", 30)) + Deep, Refuse(Element(new string('[', 31) + new string(']', 31))));
        Assert.Equal("facts.v" + string.Concat(Enumerable.Repeat(".a", 30)) + Deep, Refuse(Element(string.Concat(Enumerable.Repeat("{\"a\":", 31)) + "1" + new string('}', 31))));
    }

    private enum Tier
    {
        Vip,
    }

    private sealed record Order(int Amount);

    /// <summary>A dictionary that lists what it is given.</summary>
    private sealed class Pairs(params KeyValuePair<string, object?>[] pairs) : IReadOnlyDictionary<string, object?>
    {
        public int Count => pairs.Length;
        public IEnumerable<string> Keys => pairs.Select(pair => pair.Key);
        public IEnumerable<object?> Values => pairs.Select(pair => pair.Value);
        public object? this[string key] => pairs.First(pair => pair.Key == key).Value;
        public bool ContainsKey(string key) => throw new NotSupportedException();
        public bool TryGetValue(string key, out object? value) => throw new NotSupportedException();
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => pairs.AsEnumerable().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void WhatIsRefused()
    {
        var list = new List<object?>();
        list.Add(list);
        var members = new Dictionary<string, object?>();
        members["b"] = members;
        const string NoOrder = ", a collection whose order the client cannot rely on";
        const string NotSent = ", which the client does not send";
        foreach ((object? value, string problem) in new (object?, string)[]
        {
            (double.NaN, "facts.v is NaN, which JSON cannot carry"),
            (float.PositiveInfinity, "facts.v is Infinity, which JSON cannot carry"),
            (new[] { 1, double.NegativeInfinity }, "facts.v[1] is -Infinity, which JSON cannot carry"),
            (new HashSet<int> { 1 }, "facts.v has type System.Collections.Generic.HashSet`1[System.Int32]" + NoOrder),
            (new SortedSet<int> { 1 }, "facts.v has type System.Collections.Generic.SortedSet`1[System.Int32]" + NoOrder),
            (new Queue<int>(), "facts.v has type System.Collections.Generic.Queue`1[System.Int32]" + NoOrder),
            (new Dictionary<string, int>().Values, "facts.v has type System.Collections.Generic.Dictionary`2+ValueCollection[System.String,System.Int32]" + NoOrder),
            (new KeyValuePair<Order, string>[1].Where(_ => true), "facts.v has type System.Linq.Enumerable+ArrayWhereIterator`1[System.Collections.Generic.KeyValuePair`2[LexQ.Tests.BodyTests+Order,System.String]]" + NoOrder),
            (new Ints(), "facts.v has type LexQ.Tests.BodyTests+Ints" + NoOrder),
            (new Counts(), "facts.v has type LexQ.Tests.BodyTests+Counts" + NoOrder),
            ("secret"u8.ToArray(), "facts.v has type System.Byte[]" + NotSent),
            (new List<byte>(), "facts.v has type System.Collections.Generic.List`1[System.Byte]" + NotSent),
            (new int[1, 1], "facts.v has type System.Int32[,]" + NotSent),
            (Tier.Vip, "facts.v has type LexQ.Tests.BodyTests+Tier" + NotSent),
            ('s', "facts.v has type System.Char" + NotSent),
            (Half.One, "facts.v has type System.Half" + NotSent),
            (DateTime.UnixEpoch, "facts.v has type System.DateTime" + NotSent),
            (DateTimeOffset.UnixEpoch, "facts.v has type System.DateTimeOffset" + NotSent),
            (new DateOnly(2026, 1, 1), "facts.v has type System.DateOnly" + NotSent),
            (TimeSpan.Zero, "facts.v has type System.TimeSpan" + NotSent),
            (Guid.Empty, "facts.v has type System.Guid" + NotSent),
            (new Uri("https://lexq.io"), "facts.v has type System.Uri" + NotSent),
            (new Order(1), "facts.v has type LexQ.Tests.BodyTests+Order" + NotSent),
            (JsonNode.Parse("{}"), "facts.v has type System.Text.Json.Nodes.JsonObject" + NotSent),
            (JsonNode.Parse("[]"), "facts.v has type System.Text.Json.Nodes.JsonArray" + NotSent),
            (JsonDocument.Parse("[]"), "facts.v has type System.Text.Json.JsonDocument" + NotSent),
            (new { é = 1 }, "facts.v has type <>f__AnonymousType0`1[System.Int32]" + NotSent),
            (new Größe(), "facts.v has a type the client does not send"),
            (new Dictionary<int, string> { [1] = "secret" }, "facts.v has a key that is not a string, which JSON cannot carry"),
            (new Pairs(new("a", 1), new("b", 2), new("a", 3)), "facts.v has the same key twice, which a JSON object should not hold"),
            (list, "facts.v[0] contains itself, which JSON cannot carry"),
            (members, "facts.v.b contains itself, which JSON cannot carry"),
            (Nested(31, InList), "facts.v" + string.Concat(Enumerable.Repeat("[0]", 30)) + " would nest the request body more than 32 levels deep"),
            (Nested(31, InObject), "facts.v" + string.Concat(Enumerable.Repeat(".a", 30)) + " would nest the request body more than 32 levels deep"),
            // The path of a value leaves out the values that came before it.
            (new Dictionary<string, object?> { ["a"] = new[] { 1 }, ["b"] = new Dictionary<string, object?> { ["c"] = 1, ["d"] = double.NaN } }, "facts.v.b.d is NaN, which JSON cannot carry"),
        })
        {
            Assert.Equal(problem, Refuse(value));
        }
        Assert.Equal("facts has the same key twice, which a JSON object should not hold", Assert.Throws<RefusedException>(() =>
            BodyWriter.Write(new Pairs(new("a", 1), new("a", 1)), null)).Message);
    }

    private sealed class Größe;

    /// <summary>A list that is no IList.</summary>
    private sealed class Ints : IReadOnlyList<int>
    {
        public int Count => 1;
        public int this[int index] => 1;
        public IEnumerator<int> GetEnumerator() => Enumerable.Repeat(1, 1).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A dictionary that is no IDictionary.</summary>
    private sealed class Counts : IReadOnlyDictionary<string, int>
    {
        public int Count => 0;
        public IEnumerable<string> Keys => [];
        public IEnumerable<int> Values => [];
        public int this[string key] => throw new KeyNotFoundException();
        public bool ContainsKey(string key) => false;
        public bool TryGetValue(string key, out int value) => (value = 0) != 0;
        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, int>>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void TheContextsGoOutAsTheFactsDo()
    {
        // LexQ ignores a trafficKey in the facts, and the client leaves it there.
        var facts = new Dictionary<string, object?> { ["trafficKey"] = "k" };
        string Write(Dictionary<string, object?>? contexts) => Encoding.UTF8.GetString(BodyWriter.Write(facts, contexts).Span);
        Assert.Equal("""{"facts":{"trafficKey":"k"}}""", Write(null));
        Assert.Equal(
            """{"facts":{"trafficKey":"k"},"contexts":{"a":null,"b":""" + new string('[', 30) + "null" + new string(']', 30) + "}}",
            Write(new() { ["a"] = null, ["b"] = Nested(30, InList) }));
        foreach ((object value, string problem) in new[]
        {
            (Nested(31, InList), string.Concat(Enumerable.Repeat("[0]", 30)) + " would nest the request body more than 32 levels deep"),
            (double.NaN, " is NaN, which JSON cannot carry"),
        })
        {
            Assert.Equal("contexts.a" + problem, Assert.Throws<RefusedException>(() => Write(new() { ["a"] = value })).Message);
        }
    }

    [Fact]
    public void AKeyPathIsOneLineOfBoundedLength()
    {
        foreach ((string key, string path) in new[]
        {
            ("a\nb\u202e\U000e0041", "facts.a\\u000ab\\u202e\\udb40\\udc41"),
            ("\ud800", "facts.\\ud800"),
            (new string('k', 294), "facts." + new string('k', 294)),
            (new string('k', 295), "facts." + new string('k', 294) + "..."),
            (new string('k', 293) + "😀", "facts." + new string('k', 293) + "..."),
            (new string('k', 290) + "\n", "facts." + new string('k', 290) + "\\u00..."),
            (new string('k', 1_000_000), "facts." + new string('k', 294) + "..."),
        })
        {
            Assert.Equal(path + " is NaN, which JSON cannot carry", Refuse(double.NaN, key));
        }
    }

    private static object? Read(string body)
    {
        Assert.Null(BodyReader.Read(Encoding.UTF8.GetBytes(body), out object? document));
        return document;
    }

    [Fact]
    public void WhatIsRead()
    {
        Assert.Equal("""{"a":[true,false,null,"s",{}],"b":[]}""", JsonSerializer.Serialize(Read(" {\"a\" : [ true , false , null , \"s\" , { } ] , \"b\" : [ ] } \t\r\n")));

        string[] numbers = ["1.50", "-0", "-0.0", "0.0000001", "1e-07", "1E+400", "1234567890123456789012345678901234.567890"];
        Assert.Equal(numbers, Assert.IsType<List<object?>>(Read($"[{string.Join(',', numbers)}]")).Select(number => Assert.IsType<LexqDecimal>(number).ToString()));

        foreach ((string body, string text) in new[]
        {
            ("""
             "q\"b\\s\/\b\f\n\r\t\u0041\u00e9"
             """, "q\"b\\s/\b\f\n\r\tAé"),
            ("\"\\ud83d\\uDE00 😀\u007f\u2028\"", "😀 😀\u007f\u2028"),
            ("""
             "\uD800"
             """, "\ud800"),
            ("""
             "a\uDC00b"
             """, "a\udc00b"),
            ("""
             "\ud800\ud83d\ude00"
             """, "\ud800😀"),
            ("""
             "\udc00\ud800"
             """, "\udc00\ud800"),
            ("""
             "\ud800\u0041"
             """, "\ud800A"),
            ("""
             "\u0000"
             """, "\0"),
            ("\"\"", ""),
        })
        {
            Assert.Equal(text, Read(body));
        }

        // The last value of a repeated key counts, and no name of a key means anything.
        Assert.Equal<Dictionary<string, object?>>(
            new() { ["a"] = (LexqDecimal)3, ["b"] = (LexqDecimal)2, [""] = null, ["$type"] = "x", ["@class"] = "x" },
            Assert.IsType<Dictionary<string, object?>>(Read("""{"a":1,"b":2,"a":3,"":null,"$type":"x","@class":"x"}""")));
    }

    [Fact]
    public void WhatIsNotJson()
    {
        foreach (string body in new[]
        {
            "", " ", "{", "[", "[1,]", """{"a":1,}""", """{"a" 1}""", """{"a":}""", "{a:1}", """{"a":1 "b":2}""", """{,"a":1}""", "[1 2]", "[,1]", "{} {}", "[1]]", """{"a":1}x""", "[1}", """{"a":1]""", "{1:2}",
            "01", "-01", "1.", ".5", "+1", "1e", "1e+", "-", "- 1", "0x1", "1_000", "NaN", "Infinity", "-Infinity", "tru", "nul", "True", "truefalse",
            "\"unterminated", "\"\\", "\"\\\"", """
            "\x"
            """, """
            "\u12G4"
            """, """
            "\u123"
            """, """
            "\u+123"
            """, """
            "\u-123"
            """, """
            "\u 123"
            """, """
            "\u0x12"
            """, """
            "\u1_23"
            """, "\"\\u٣٣\"", "\"a\u0001\"", "\"a\nb\"", "'a'",
            "\ufeff{}", "\u00a0{}", "/**/{}", "[1,//\n2]",
        })
        {
            Assert.Equal(" with a body that is not JSON", BodyReader.Read(Encoding.UTF8.GetBytes(body), out _));
        }
        // Bytes that are not UTF-8: a lone byte, a surrogate, a longer form than needed, and a cut one.
        foreach (byte[] body in new[] { "\"\xff\"", "\"\xed\xa0\x80\"", "\"\xc0\xaf\"", "\"\xe2\x82\"", "\xc3\x28" }.Select(Encoding.Latin1.GetBytes))
        {
            Assert.Equal(" with a body that is not JSON", BodyReader.Read(body, out _));
        }
    }

    [Theory]
    [InlineData("[", "]")]
    [InlineData("{\"a\":", "}")]
    public void HowDeepABodyNests(string open, string close)
    {
        string Body(int levels) => string.Concat(Enumerable.Repeat(open, levels)) + "1" + string.Concat(Enumerable.Repeat(close, levels));
        Read(Body(64));
        Assert.Equal(" with a body nested deeper than 64 levels", BodyReader.Read(Encoding.UTF8.GetBytes(Body(65)), out _));
        // The depth of a body never grows the stack.
        Assert.Equal(" with a body nested deeper than 64 levels", BodyReader.Read(Encoding.UTF8.GetBytes(Body(1_000_000)), out _));
    }

    [Fact]
    public void HowLongANumberIs()
    {
        foreach (string number in new[] { new string('9', 10_000), "-1." + new string('5', 9_993) + "e+10" })
        {
            Assert.Equal(number, Assert.IsType<List<object?>>(Read($"[{number}]")).Single()!.ToString());
            Assert.Equal(" with a number longer than 10000 characters", BodyReader.Read(Encoding.UTF8.GetBytes($"[{number}0]"), out _));
        }
    }

    [Fact]
    public void WhatWasReadGoesOutUnchanged()
    {
        const string Facts = """{"a":[1.50,-0,1E+400,1e-7,1234567890123456789012345678901234.567890,true,null],"é😀":{"s":"\ud800\"\u0001"}}""";
        Assert.Equal(Facts, Write(Read(Facts)));
    }
}
