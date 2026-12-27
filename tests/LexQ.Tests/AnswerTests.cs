using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using static LexQ.Tests.Answers;
using static LexQ.Tests.RawServer;

namespace LexQ.Tests;

public sealed class AnswerTests
{
    private static readonly Dictionary<string, object?> s_noFacts = [];

    /// <summary>Makes one attempt that gets the answer, and returns the result.</summary>
    private static ExecuteResult<string> Get(int status, string body) => new FakeLexq(new LexqClientOptions { Retries = false }, Raw(status, body)).Execute();

    /// <summary>
    /// The single-group response that the Execution API reference shows, as the reference writes it
    /// (https://docs.lexq.io/api/execution.md, "Response").
    /// </summary>
    private const string Documented = """
        {
          "result": "SUCCESS",
          "data": {
            "traceId": "2e31f2b8-...",
            "executedAt": "2026-04-27T09:44:10.512384Z",
            "totalProcessingTimeMs": 3,
            "inputFacts": {
              "userId": "user_abc",
              "paymentAmount": 150000,
              "customerTier": "VIP"
            },
            "inputContexts": {
              "channel": "mobile-app"
            },
            "mutatedFacts": {
              "paymentAmount": 135000
            },
            "generatedVariables": {
              "paymentAmount__delta": -15000
            },
            "executionTraces": [
              {
                "policyGroupId": "01f2b274-...",
                "policyVersionId": "a6062090-...",
                "ruleId": "3b16ced1-...",
                "ruleName": "VIP 10% Discount",
                "matched": true,
                "matchExpression": "(customerTier == 'VIP') && (paymentAmount >= 100000)",
                "generatedActions": [
                  {
                    "type": "MUTATE_FACT",
                    "parameters": { "method": "PERCENTAGE", "operand": 10, "operator": "SUB", "targetVar": "paymentAmount" }
                  }
                ]
              }
            ],
            "decisionTraces": [
              {
                "ruleId": "3b16ced1-...",
                "ruleName": "VIP 10% Discount",
                "policyGroupId": "01f2b274-...",
                "policyVersionId": "a6062090-...",
                "status": "SELECTED",
                "reasonCode": "FINAL_WINNER",
                "reasonDetail": null
              }
            ]
          }
        }
        """;

    [Fact]
    public void ADecisionHoldsEveryFieldLexqSent()
    {
        ExecuteResult<string> result = Get(200, Documented);
        Assert.Equal(Source.Lexq, result.Source);
        Decision decision = result.Decision!;
        JsonNode data = JsonNode.Parse(Documented)!["data"]!;
        Assert.True(JsonNode.DeepEquals(data, JsonSerializer.SerializeToNode(decision.Data)));
        Assert.True(JsonNode.DeepEquals(data, JsonSerializer.SerializeToNode(decision.Data, GeneratedJson.Default.IReadOnlyDictionaryStringObject)));

        Assert.Equal("2e31f2b8-...", decision.TraceId);
        Assert.Equal("2026-04-27T09:44:10.512384Z", decision.ExecutedAt);
        Assert.Equal(3, decision.TotalProcessingTimeMs);
        Assert.Equal(3L, decision.Data["totalProcessingTimeMs"]);
        Holds(new() { ["userId"] = "user_abc", ["paymentAmount"] = (LexqDecimal)150000, ["customerTier"] = "VIP" }, decision.InputFacts);
        Holds(new() { ["channel"] = "mobile-app" }, decision.InputContexts);
        Holds(new() { ["paymentAmount"] = (LexqDecimal)135000 }, decision.MutatedFacts);
        Holds(new() { ["paymentAmount__delta"] = (LexqDecimal)(-15000) }, decision.GeneratedVariables);
        // Each field that a property names is the one in Data.
        foreach ((string name, object field) in new (string, object)[]
        {
            ("inputFacts", decision.InputFacts),
            ("inputContexts", decision.InputContexts),
            ("mutatedFacts", decision.MutatedFacts),
            ("generatedVariables", decision.GeneratedVariables),
        })
        {
            Assert.Same(decision.Data[name], field);
        }
        Assert.Same(Assert.IsType<List<object?>>(decision.Data["executionTraces"]).Single(), decision.ExecutionTraces.Single());
        Assert.Same(Assert.IsType<List<object?>>(decision.Data["decisionTraces"]).Single(), decision.DecisionTraces.Single());
        Assert.Equal(9, decision.Data.Count);

        static void Holds(Dictionary<string, object?> expected, IReadOnlyDictionary<string, object?> layer) => Assert.Equal<IReadOnlyDictionary<string, object?>>(expected, layer);
    }

    private const string Required = """
        "traceId":"t","executedAt":"now","totalProcessingTimeMs":1
        """;

    private static Decision Decide(string fields) => Get(201, Success(fields)).Decision!;

    [Theory]
    [InlineData("")]
    [InlineData(""","inputFacts":null,"inputContexts":null,"mutatedFacts":null,"generatedVariables":null,"executionTraces":null,"decisionTraces":null""")]
    public void WhatLexqLeavesOutIsEmpty(string rest)
    {
        Decision decision = Decide(Required + rest);
        Assert.All(new[] { decision.InputFacts, decision.InputContexts, decision.MutatedFacts, decision.GeneratedVariables }, Assert.Empty);
        Assert.All(new[] { decision.ExecutionTraces, decision.DecisionTraces }, Assert.Empty);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(299)]
    public void ASuccessCarriesADecision(int status) => Assert.Equal("Decision", Ended(Get(status, ADecision)));

    [Fact]
    public void WhatADecisionTakes()
    {
        // A field that LexQ adds later, and one named as the result's own source.
        Decision decision = Decide(Required + ""","later":{"a":[1.50]},"source":"other" """);
        Assert.Equal("""{"a":[1.50]}""", JsonSerializer.Serialize(decision.Data["later"]));
        Assert.Equal("other", decision.Data["source"]);

        // An enum value that is null, and one that the client does not know.
        decision = Decide(Required + ""","decisionTraces":[{"status":null},{"status":"LATER"}]""");
        Assert.Equal([null, "LATER"], decision.DecisionTraces.Select(trace => trace["status"]));

        // The digits and the scale of the numbers in a trace.
        decision = Decide(Required + ""","executionTraces":[{"generatedActions":[{"parameters":{"operand":1.50}}]}],"decisionTraces":[{"later":12345678901234567890.10}]""");
        Assert.Equal("""{"generatedActions":[{"parameters":{"operand":1.50}}]}""", JsonSerializer.Serialize(decision.ExecutionTraces.Single()));
        Assert.Equal("12345678901234567890.10", Assert.IsType<LexqDecimal>(decision.DecisionTraces.Single()["later"]).ToString());

        // A processing time written with an exponent.
        decision = Decide("""
            "traceId":"t","executedAt":"now","totalProcessingTimeMs":1.2e1
            """);
        Assert.Equal((12L, 12L), (decision.TotalProcessingTimeMs, decision.Data["totalProcessingTimeMs"]));

        decision = Decide(Required + ""","generatedVariables":{"isBlocked":true,"blockReason":"Too large."}""");
        Assert.Equal((true, "Too large."), (decision.GeneratedVariables["isBlocked"], decision.GeneratedVariables["blockReason"]));
    }

    private static string Nested(int levels) => new string('[', levels) + new string(']', levels);

    private static string Success(string fields) => $$$"""{"result":"SUCCESS","data":{{{{fields}}}}}""";

    private const string Redirect = ", a redirect, which the client does not follow";
    private const string BadDecision = "200 with result SUCCESS but a decision ";

    private static readonly Dictionary<string, (int Status, string Body, string Message, string? Code, string? TraceId)> s_failures = new()
    {
        ["an error"] = (400, """{"result":"ERROR","errorCode":"P-015","message":"Missing fact: tier","data":{"traceId":"trace_2-A"}}""", "400 P-015: Missing fact: tier", "P-015", "trace_2-A"),
        ["an error on a 200"] = (200, """{"result":"ERROR","errorCode":"X-001","message":"m"}""", "200 X-001 without result SUCCESS: m", "X-001", null),
        ["a 401 without a body"] = (401, "", "401 with a body that is not JSON", null, null),
        ["a redirect"] = (302, "", "302" + Redirect, null, null),
        ["a redirect with a code and a trace ID"] = (307, """{"result":"ERROR","errorCode":"X-1","message":"m","data":{"traceId":"t"}}""", "307 X-1" + Redirect + ": m", "X-1", "t"),
        ["a redirect with a decision"] = (307, ADecision, "307" + Redirect, null, null),
        ["HTML"] = (502, "<html>secret</html>", "502 with a body that is not JSON", null, null),
        ["a list"] = (200, "[]", "200 with JSON that is not an object", null, null),
        ["null"] = (200, "null", "200 with JSON that is not an object", null, null),
        ["a result other than SUCCESS"] = (200, """{"result":"success","data":{}}""", "200 without result SUCCESS", null, null),
        ["no result"] = (500, """{"timestamp":1}""", "500", null, null),
        ["a code and a message without a result"] = (400, """{"errorCode":"X-001","message":"m"}""", "400 X-001: m", "X-001", null),
        ["a decision on a 404"] = (404, ADecision, "404 with result SUCCESS, which only a 2xx status can carry", null, null),
        ["a decision on a 500"] = (500, ADecision, "500 with result SUCCESS, which only a 2xx status can carry", null, null),
        ["a success without data"] = (200, """{"result":"SUCCESS"}""", "200 with result SUCCESS but no data", null, null),
        ["a success with data that is a list"] = (200, """{"result":"SUCCESS","data":[]}""", "200 with result SUCCESS but no data", null, null),
        ["no traceId"] = (200, Success(""" "executedAt":"now" """), BadDecision + "without a traceId", null, null),
        ["an empty traceId"] = (200, Success(""" "traceId":"" """), BadDecision + "without a traceId", null, null),
        ["a traceId that is a number"] = (200, Success(""" "traceId":1 """), BadDecision + "without a traceId", null, null),
        ["no executedAt"] = (200, Success(""" "traceId":"t" """), BadDecision + "without executedAt", null, null),
        ["an empty executedAt"] = (200, Success(""" "traceId":"t","executedAt":"" """), BadDecision + "without executedAt", null, null),
        ["a processing time that is a string"] = (200, Success(""" "traceId":"t","executedAt":"now","totalProcessingTimeMs":"1" """), BadDecision + "whose totalProcessingTimeMs is not a number", null, null),
        ["a processing time that is not whole"] = (200, Success(""" "traceId":"t","executedAt":"now","totalProcessingTimeMs":1.5 """), BadDecision + "whose totalProcessingTimeMs is not a whole number that fits in 64 bits", null, null),
        ["a processing time of a billion digits"] = (200, Success(""" "traceId":"t","executedAt":"now","totalProcessingTimeMs":1e999999999 """), BadDecision + "whose totalProcessingTimeMs is not a whole number that fits in 64 bits", null, null),
        ["input facts that are a list"] = (200, Success(Required + ""","inputFacts":[]"""), BadDecision + "whose inputFacts is not an object", null, null),
        ["contexts that are a string"] = (200, Success(Required + ""","inputContexts":"" """), BadDecision + "whose inputContexts is not an object", null, null),
        ["mutated facts that are false"] = (200, Success(Required + ""","mutatedFacts":false"""), BadDecision + "whose mutatedFacts is not an object", null, null),
        ["generated variables that are 0"] = (200, Success(Required + ""","generatedVariables":0"""), BadDecision + "whose generatedVariables is not an object", null, null),
        ["traces that are not a list"] = (200, Success(Required + ""","executionTraces":{}"""), BadDecision + "whose executionTraces is not a list of objects", null, null),
        ["traces that are not objects"] = (200, Success(Required + ""","decisionTraces":[{},null]"""), BadDecision + "whose decisionTraces is not a list of objects", null, null),
        ["a code under another key"] = (400, """{"result":"ERROR","code":"P-015","message":"m"}""", "400: m", null, null),
        ["a code of another form"] = (400, """{"result":"ERROR","errorCode":"P 015","message":"m"}""", "400: m", null, null),
        ["a code that is a number"] = (400, """{"result":"ERROR","errorCode":15,"message":"m"}""", "400: m", null, null),
        ["an empty code"] = (400, """{"result":"ERROR","errorCode":"","message":""}""", "400", null, null),
        ["a code that is too long"] = (400, $$"""{"result":"ERROR","errorCode":"{{new string('A', 33)}}"}""", "400", null, null),
        ["the longest code and trace ID"] = (400, $$$"""{"result":"ERROR","errorCode":"{{{new string('A', 32)}}}","data":{"traceId":"{{{new string('b', 64)}}}"}}""", "400 " + new string('A', 32), new string('A', 32), new string('b', 64)),
        ["a trace ID that is too long"] = (400, $$$"""{"result":"ERROR","data":{"traceId":"{{{new string('b', 65)}}}"}}""", "400", null, null),
        ["a trace ID that would break a line"] = (400, """{"result":"ERROR","data":{"traceId":"a\nb"}}""", "400", null, null),
        ["a trace ID outside ASCII"] = (400, """{"result":"ERROR","data":{"traceId":"\u00e9"}}""", "400", null, null),
        ["a trace ID without result ERROR"] = (400, """{"data":{"traceId":"t"}}""", "400", null, null),
        ["a message of several lines"] = (400, """{"result":"ERROR","message":" \u2003a\n\r\u202eb\u2028 "}""", "400: a b", null, null),
        ["a message that is a number"] = (400, """{"result":"ERROR","message":1}""", "400", null, null),
        ["a message that is too long"] = (400, $$"""{"result":"ERROR","message":"{{new string('a', 1001)}}"}""", "400: " + new string('a', 1000) + "...", null, null),
        ["a redirect with a body past the size limit"] = (301, new string(' ', Contract.MaxResponseBytes + 1), "301" + Redirect, null, null),
    };

    public static TheoryData<string> Failures => [.. s_failures.Keys];

    [Theory]
    [MemberData(nameof(Failures))]
    public void AnAnswerThatIsNotADecision(string name)
    {
        (int status, string body, string message, string? code, string? traceId) = s_failures[name];
        LexqException error = Get(status, body).Error!;
        Assert.Equal((Reason.Response, status, "LexQ answered " + message, code, traceId), (error.Reason, error.Status, error.Message, error.ErrorCode, error.TraceId));
        Attempt attempt = Assert.Single(error.Attempts);
        Assert.Equal((Outcome.Response, status, code), (attempt.Outcome, attempt.Status, attempt.ErrorCode));
    }

    [Fact]
    public void ABodyAtALimitIsADecisionAndOnePastItIsNot()
    {
        static string With(string value) => Success(Required + ""","inputFacts":{"a":""" + value + "}");
        (Func<int, string> Body, string Problem)[] limits =
        [
            (past => ADecision.PadRight((16 * 1024 * 1024) + past), "a body larger than 16777216 bytes"),
            // The body, data, and inputFacts take three levels.
            (past => With(Nested(64 - 3 + past)), "a body nested deeper than 64 levels"),
            // The sign counts.
            (past => With("-" + new string('1', 10_000 - 1 + past)), "a number longer than 10000 characters"),
        ];
        Assert.All(limits, limit =>
        {
            Assert.Equal("Decision", Ended(Get(200, limit.Body(0))));
            Assert.Equal("LexQ answered 200 with " + limit.Problem, Get(200, limit.Body(1)).Error!.Message);
        });
    }

    /// <summary>Makes one attempt that gets these bytes, after which the server closes the connection or not.</summary>
    private static async Task<ExecuteResult<string>> GetBytesAsync(string[] bytes, bool closes = false)
    {
        using var server = new RawServer(async request =>
        {
            foreach (string part in bytes)
            {
                await request.AnswerAsync(part);
            }
            return !closes;
        });
        using LexqClient client = server.Connect(new() { Retries = false, Deadline = Seconds(60) });
        return await client.ExecuteAsync("g", s_noFacts, _ => "fallback");
    }

    [Fact]
    public async Task ABodyPastTheSizeLimitWithoutALength()
    {
        static string Chunk(string text) => $"{text.Length:x}\r\n{text}\r\n";
        string[] whole = ["HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", Chunk(ADecision.PadRight(0x100000)), .. Enumerable.Repeat(Chunk(new string(' ', 0x100000)), 15)];
        ExecuteResult<string> result = await GetBytesAsync([.. whole, Chunk(" "), "0\r\n\r\n"]);
        Assert.Equal("LexQ answered 200 with a body larger than 16777216 bytes", result.Error!.Message);

        // One of exactly the limit is read whole.
        Assert.Equal("Decision", Ended(await GetBytesAsync([.. whole, "0\r\n\r\n"])));
    }

    /// <summary>A connection that says how many bytes the client reads from it.</summary>
    private sealed class CountedStream(Socket socket, Action<int> count) : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            count(read);
            return read;
        }
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n", "")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n", "10000\r\n")]
    public async Task ABodyPastTheSizeLimitIsReadNoFurther(string head, string size)
    {
        // The body never ends.
        string part = size + new string(' ', 0x10000) + (size.Length > 0 ? "\r\n" : "");
        using var server = new RawServer(async request =>
        {
            await request.AnswerAsync(head);
            while (true)
            {
                await request.AnswerAsync(part);
            }
        });
        long read = 0;
        using LexqClient client = server.Connect(new() { Retries = false, Deadline = Seconds(60) }, handler => handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
            return new CountedStream(socket, more => Interlocked.Add(ref read, more));
        });
        ExecuteResult<string> result = await client.ExecuteAsync("g", s_noFacts, _ => "fallback");
        Assert.Equal("LexQ answered 200 with a body larger than 16777216 bytes", result.Error!.Message);
        // Whatever still reads gets a second to do so.
        await Task.Delay(Seconds(1));
        Assert.InRange(Interlocked.Read(ref read), Contract.MaxResponseBytes + 1, Contract.MaxResponseBytes + (32 * 1024));
    }

    [Fact]
    public async Task ABodyDeclaredPastTheSizeLimitIsNotRead()
    {
        // The body never comes, so a client that waited for it would time out.
        ExecuteResult<string> result = await GetBytesAsync([$"HTTP/1.1 200 OK\r\nContent-Length: {Contract.MaxResponseBytes + 1}\r\n\r\n"]);
        Assert.Equal("LexQ answered 200 with a body larger than 16777216 bytes", result.Error!.Message);
    }

    [Fact]
    public async Task ABodyOfSeveralPieces()
    {
        string body = Success(Required + $$""","inputFacts":{"a":"{{new string('é', 50_000)}}"}""");
        foreach (string head in new[] { $"Content-Length: {body.Length + 50_000}\r\n", "" })
        {
            ExecuteResult<string> result = await GetBytesAsync(["HTTP/1.1 200 OK\r\n" + head + "\r\n", body[..100], body[100..30_000], body[30_000..]], closes: head.Length == 0);
            Assert.Equal(new string('é', 50_000), result.Decision!.InputFacts["a"]);
        }
    }

    [Fact]
    public async Task InterimAnswersAreSkipped()
    {
        ExecuteResult<string> result = await GetBytesAsync(
        [
            .. Enumerable.Repeat("HTTP/1.1 100 Continue\r\n\r\n", 5000),
            "HTTP/1.1 102 Processing\r\n\r\nHTTP/1.1 199 Later\r\n\r\n",
            // Together larger than what .NET takes by default, and than any one answer needs.
            .. Enumerable.Repeat($"HTTP/1.1 103 Early Hints\r\nLink: </{new string('a', 1_000_000)}>\r\n\r\n", 11),
            Http(200, ADecision),
        ]);
        Assert.Equal("Decision", Ended(result));
    }

    [Fact]
    public async Task InterimAnswersLargerThanTheClientSkips()
    {
        ExecuteResult<string> result = await GetBytesAsync(
        [
            .. Enumerable.Repeat($"HTTP/1.1 103 Early Hints\r\nLink: </{new string('a', 1_000_000)}>\r\n\r\n", 17),
            Http(200, ADecision),
        ]);
        Assert.Equal("Could not reach LexQ: ConfigurationLimitExceeded", result.Error!.Message);
    }

    [Theory]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n", "101 Switching Protocols")]
    [InlineData("", "ResponseEnded")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 1", "ResponseEnded")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{", "ResponseEnded")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\n{", "ResponseEnded")]
    [InlineData("secret\r\n\r\n", "InvalidResponse")]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nsecret\r\n", "InvalidResponse")]
    [InlineData("HTTP/1.1 2000 OK\r\n\r\n", "InvalidResponse")]
    public async Task AnAnswerThatIsNotWhole(string answer, string problem)
    {
        LexqException error = (await GetBytesAsync([answer], closes: true)).Error!;
        Assert.Equal((Reason.Connection, null, "Could not reach LexQ: " + problem), (error.Reason, error.Status, error.Message));
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTextOfAResultShowsNoFact()
    {
        ExecuteResult<string> decision = Get(200, Success(""" "traceId":"t\n1","executedAt":"now","totalProcessingTimeMs":1,"inputFacts":{"a":"secret"} """));
        Assert.Equal("Decision { TraceId = t 1 }", decision.Decision!.ToString());
        Assert.Equal("ExecuteResult { Source = Lexq, Decision = Decision { TraceId = t 1 } }", decision.ToString());
        Assert.Equal("ExecuteResult { Source = Fallback, Reason = Response }", Get(400, "").ToString());
    }
}
