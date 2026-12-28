using System.Diagnostics;
using static LexQ.Tests.Answers;

namespace LexQ.Tests;

public sealed class ExecuteTests
{
    [Fact]
    public void ACallThatGetsNoAnswerEndsAtItsDeadline()
    {
        var lexq = new FakeLexq(Hangs);
        ExecuteResult<string> result = lexq.Execute();

        Assert.Equal(Seconds(15), lexq.Clock.Now);
        Assert.Equal("Deadline after 2 attempts", Ended(result));
        Assert.Equal(Source.Fallback, result.Source);
        Assert.Equal("fallback", result.Value);
        Assert.Equal("LexQ did not answer within the 15000 ms deadline", result.Error!.Message);
        Attempt first = result.Error.Attempts[0], second = result.Error.Attempts[1];
        Assert.Equal((Outcome.Timeout, Seconds(10)), (first.Outcome, first.Duration));
        Assert.Equal(Outcome.Timeout, second.Outcome);
        Assert.InRange(second.Duration, Ms(4900), Ms(4950));
        Assert.Equal(2, lexq.Requests.Count);
    }

    private static readonly Dictionary<string, (LexqClientOptions? Client, ExecuteOptions? Call, double Seconds, string Ended)> s_deadlines = new()
    {
        ["the client's"] = (new() { Deadline = Seconds(3) }, null, 3, "Deadline after 1 attempts"),
        ["the call's over the client's"] = (new() { Deadline = Seconds(3) }, new() { Deadline = Seconds(4) }, 4, "Deadline after 1 attempts"),
        ["the whole deadline for one attempt without retries"] = (null, new() { Retries = false }, 15, "Deadline after 1 attempts"),
        ["the attempt timeout when it used up the one retry"] = (null, new() { Deadline = Seconds(60) }, 20, "Timeout after 2 attempts"),
        ["a shorter attempt timeout"] = (new() { AttemptTimeout = Seconds(1) }, null, 2, "Timeout after 2 attempts"),
        ["a deadline as long as the attempt timeout"] = (null, new() { Deadline = Seconds(10) }, 10, "Deadline after 1 attempts"),
        ["the longest"] = (new() { Deadline = TimeSpan.FromDays(1), AttemptTimeout = TimeSpan.FromDays(1) }, null, 86400, "Deadline after 1 attempts"),
    };

    public static TheoryData<string> Deadlines => [.. s_deadlines.Keys];

    [Theory]
    [MemberData(nameof(Deadlines))]
    public void WhatEndsACall(string name)
    {
        (LexqClientOptions? client, ExecuteOptions? call, double seconds, string ended) = s_deadlines[name];
        var lexq = new FakeLexq(client, Hangs);
        ExecuteResult<string> result = lexq.Execute(call);
        Assert.Equal(ended, Ended(result));
        // Without the wait before the second attempt.
        TimeSpan wait = result.Error!.Reason == Reason.Timeout ? lexq.Requests[1].At - result.Error.Attempts[0].Duration : TimeSpan.Zero;
        Assert.Equal(Seconds(seconds), lexq.Clock.Now - wait);
    }

    /// <summary>Facts that take a while to read.</summary>
    private sealed class SlowList(VirtualClock clock, TimeSpan time) : List<object?>, System.Collections.IEnumerable
    {
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            clock.Pass(time);
            return GetEnumerator();
        }
    }

    [Fact]
    public void ACallThatRunsOutOfTimeBeforeItsFirstAttemptSendsNothing()
    {
        var lexq = new FakeLexq(Decides);
        ExecuteResult<string> result = lexq.Execute(facts: new() { ["a"] = new SlowList(lexq.Clock, Seconds(15)) });
        Assert.Equal("Deadline after 0 attempts", Ended(result));
        Assert.Equal("LexQ did not answer within the 15000 ms deadline", result.Error!.Message);
        Assert.Empty(lexq.Requests);
    }

    [Fact]
    public void ADecisionAfterATimeout()
    {
        ExecuteResult<string> result = new FakeLexq(Hangs, Decides).Execute();
        Assert.Equal(Source.Lexq, result.Source);
        Assert.Equal("trace-1", result.Decision!.TraceId);
        Assert.Null(result.Error);
        Assert.Throws<InvalidOperationException>(() => result.Value);
    }

    private static readonly (int, int) s_afterFirst = (50, 100), s_afterSecond = (100, 200), s_afterThird = (200, 400), s_long = (1000, 1500);

    private static readonly Dictionary<string, (Responder[] Answers, ExecuteOptions? Options, (int Shortest, int Longest)[] Waits, string Ended)> s_retries = new()
    {
        ["502 once"] = ([Fails(502, "X-001")], null, [s_afterFirst], "Response 502 X-001 after 2 attempts"),
        ["504 once"] = ([Raw(504, "")], null, [s_afterFirst], "Response 504 after 2 attempts"),
        ["a lost connection once"] = ([Drops], null, [s_afterFirst], "Connection after 2 attempts"),
        ["a 502 and a lost connection share the one retry"] = ([Fails(502), Drops], null, [s_afterFirst], "Connection after 2 attempts"),
        ["a lost connection and a 504 share it"] = ([Drops, Raw(504, "")], null, [s_afterFirst], "Response 504 after 2 attempts"),
        // The first attempt takes ten seconds.
        ["a timeout and a 504 share it"] = ([Hangs, Raw(504, "")], null, [(10_050, 10_100)], "Response 504 after 2 attempts"),
        ["a 504 and a timeout share it"] = ([Raw(504, ""), Hangs], null, [s_afterFirst], "Timeout after 2 attempts"),
        ["a 429 leaves it"] = ([Fails(429, "C-007", "1"), Fails(502), Decides], null, [(1000, 1000), s_afterSecond], "Decision"),
        ["I-002 leaves it"] = ([Fails(409, "I-002"), Drops, Decides], null, [s_long, s_afterSecond], "Decision"),
        ["503 up to four attempts"] = ([Fails(503)], null, [s_afterFirst, s_afterSecond, s_afterThird], "Response 503 after 4 attempts"),
        ["503 leaves the one retry"] = ([Fails(503), Fails(502), Fails(503), Decides], null, [s_afterFirst, s_afterSecond, s_afterThird], "Decision"),
        ["502 after a 503 after a 502"] = ([Fails(502), Fails(503), Fails(502)], null, [s_afterFirst, s_afterSecond], "Response 502 after 3 attempts"),
        ["429 without Retry-After"] = ([Fails(429, "C-007")], null, [s_long, s_long, s_long], "Response 429 C-007 after 4 attempts"),
        ["429 with seconds"] = ([Fails(429, retryAfter: "2"), Decides], null, [(2000, 2000)], "Decision"),
        ["429 with a date"] = ([Fails(429, retryAfter: "Tue, 10 Nov 2026 00:00:07 GMT"), Decides], null, [(7000, 7000)], "Decision"),
        ["429 with a Retry-After of another form"] = ([Fails(429, retryAfter: "soon"), Decides], null, [s_long], "Decision"),
        ["429 past the deadline"] = ([Fails(429, retryAfter: "15")], null, [], "Response 429 after 1 attempts"),
        ["429 with a Retry-After longer than a TimeSpan holds"] = ([Fails(429, retryAfter: "99999999999999999999")], new() { Deadline = TimeSpan.FromDays(1) }, [], "Response 429 after 1 attempts"),
        ["Retry-After counts for no other status"] = ([Fails(503, retryAfter: "5"), Decides], null, [s_afterFirst], "Decision"),
        ["I-002"] = ([Fails(409, "I-002")], null, [s_long, s_long, s_long], "Response 409 I-002 after 4 attempts"),
        ["I-002 with another status"] = ([Fails(502, "I-002"), Fails(400, "I-002"), Decides], null, [s_long, s_long], "Decision"),
        ["I-002 with Retry-After"] = ([Fails(409, "I-002", "9"), Decides], null, [s_long], "Decision"),
        ["codes that resemble P-003"] = ([Fails(503, "P-0031"), Fails(503, "p-003"), Fails(503, "XP-003"), Decides], null, [s_afterFirst, s_afterSecond, s_afterThird], "Decision"),
        ["codes that resemble I-001 and B-008"] = ([Fails(503, "I-0011"), Fails(503, "B-0081"), Fails(503, "B-999"), Decides], null, [s_afterFirst, s_afterSecond, s_afterThird], "Decision"),
        ["a code that resembles I-002 on a 502"] = ([Fails(502, "I-0021")], null, [s_afterFirst], "Response 502 I-0021 after 2 attempts"),
        ["I-002 on a 502 leaves the one retry"] = ([Fails(502, "I-002"), Fails(502), Decides], null, [s_long, s_afterSecond], "Decision"),
        ["a wait that ends at the deadline"] = ([Fails(429, retryAfter: "1")], new() { Deadline = Seconds(1) }, [], "Response 429 after 1 attempts"),
        ["none when they are off"] = ([Fails(503)], new() { Retries = false }, [], "Response 503 after 1 attempts"),
    };

    public static TheoryData<string> Retries => [.. s_retries.Keys];

    [Theory]
    [MemberData(nameof(Retries))]
    public void WhatIsSentAgainAndWhen(string name)
    {
        (Responder[] answers, ExecuteOptions? options, (int Shortest, int Longest)[] waits, string ended) = s_retries[name];
        var lexq = new FakeLexq(answers);
        Assert.Equal(ended, Ended(lexq.Execute(options)));
        TimeSpan[] waited = [.. lexq.Requests.Skip(1).Zip(lexq.Requests, (later, earlier) => later.At - earlier.At)];
        Assert.Equal(waits.Length, waited.Length);
        Assert.All(waits.Zip(waited), pair => Assert.InRange(pair.Second, Ms(pair.First.Shortest), Ms(pair.First.Longest)));
    }

    [Theory]
    [InlineData("I-001", 400, 403, 409, 429, 500, 502, 503, 504)]
    [InlineData("B-008", 400, 403, 409, 429, 500, 502, 503, 504)]
    [InlineData("P-003", 400, 403, 409, 429, 500, 502, 503, 504)]
    [InlineData("i-002", 409)]
    [InlineData("I-0021", 409)]
    [InlineData("I-002X", 409)]
    [InlineData("XI-002", 409)]
    [InlineData("", 300, 400, 401, 403, 404, 408, 409, 413, 415, 422, 500, 501, 505, 599, 600)]
    public void WhatIsNotSentAgain(string code, params int[] statuses) =>
        Assert.All(statuses, status =>
        {
            LexqException error = new FakeLexq(Fails(status, code)).Execute().Error!;
            Assert.Single(error.Attempts);
            Assert.Equal((status, code), (error.Status, error.ErrorCode ?? ""));
        });

    [Theory]
    [InlineData(true, null, 4)]
    [InlineData(false, null, 1)]
    [InlineData(false, true, 4)]
    [InlineData(true, false, 1)]
    public void RetriesCanBeTurnedOffAndOn(bool client, bool? call, int attempts)
    {
        var lexq = new FakeLexq(new LexqClientOptions { Retries = client }, Fails(503));
        Assert.Equal(attempts, lexq.Execute(new() { Retries = call }).Error!.Attempts.Count);
    }

    [Fact]
    public void EveryAttemptSendsTheSameKeyAndBytes()
    {
        var lexq = new FakeLexq(Fails(503), Fails(503), Decides);
        Dictionary<string, object?> facts = new() { ["b"] = 1, ["a"] = new object?[] { new Dictionary<string, object?> { ["z"] = 0.1, ["y"] = "\u2028" } }, ["c"] = null };
        lexq.Execute(new() { Contexts = new Dictionary<string, object?> { ["trafficKey"] = "k" } }, facts);
        lexq.Execute(new() { IdempotencyKey = "checkout-1" }, facts);

        Assert.Equal(4, lexq.Requests.Count);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", lexq.Requests[0].Key);
        Assert.All(lexq.Requests[1..3], again => Assert.Equal((lexq.Requests[0].Key, lexq.Requests[0].Body), (again.Key, again.Body)));
        Assert.Equal("checkout-1", lexq.Requests[3].Key);
    }

    [Fact]
    public void EachCallGetsItsOwnKey()
    {
        var lexq = new FakeLexq(Decides);
        lexq.Execute();
        lexq.Execute();
        Assert.NotEqual(lexq.Requests[0].Key, lexq.Requests[1].Key);
    }

    [Fact]
    public void TheErrorListsEveryAttempt()
    {
        var lexq = new FakeLexq(Hangs, Fails(503, "X-001"), Fails(429, "C-007", "0"), After(Ms(20), Fails(400, "P-015")));
        LexqException error = lexq.Execute().Error!;
        Assert.Equal<(Outcome, int?, string?, TimeSpan)>(
            [
                (Outcome.Timeout, null, null, Seconds(10)),
                (Outcome.Response, 503, "X-001", TimeSpan.Zero),
                (Outcome.Response, 429, "C-007", TimeSpan.Zero),
                (Outcome.Response, 400, "P-015", Ms(20)),
            ],
            error.Attempts.Select(attempt => (attempt.Outcome, attempt.Status, attempt.ErrorCode, attempt.Duration)));
        Assert.Equal(lexq.Requests[0].Key, error.IdempotencyKey);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void AnErrorWithoutAnAnswerKeepsNothingOfAnEarlierOne()
    {
        Responder earlier = Raw(503, """{"result":"ERROR","errorCode":"X-001","message":"m","data":{"traceId":"t"}}""");
        LexqException error = new FakeLexq(earlier).Execute().Error!;
        Assert.Equal((503, "X-001", "t"), (error.Status, error.ErrorCode, error.TraceId));
        foreach ((Responder then, double deadline, string ended) in new[]
        {
            (Hangs, 5.0, "Deadline after 2 attempts"),
            (Hangs, 60.0, "Timeout after 3 attempts"),
            (Drops, 15.0, "Connection after 3 attempts"),
        })
        {
            ExecuteResult<string> result = new FakeLexq(earlier, then).Execute(new() { Deadline = Seconds(deadline), IdempotencyKey = "key-1" });
            // This text has the status and the code of an error that holds them.
            Assert.Equal(ended, Ended(result));
            Assert.Equal((null, "key-1"), (result.Error!.TraceId, result.Error.IdempotencyKey));
        }
    }

    /// <summary>Keeps what the test's own calls write, and passes on what others write, such as the test runner.</summary>
    private sealed class Recorder(TextWriter others) : TextWriter
    {
        private readonly AsyncLocal<bool> _isTest = new() { Value = true };

        internal System.Text.StringBuilder Written { get; } = new();

        public override System.Text.Encoding Encoding => others.Encoding;

        public override void Write(char value)
        {
            if (_isTest.Value)
            {
                Written.Append(value);
            }
            else
            {
                others.Write(value);
            }
        }
    }

    [Fact]
    public void TheClientWritesNothing()
    {
        TextWriter output = Console.Out, errors = Console.Error;
        using var recorder = new Recorder(output);
        using var traces = new TextWriterTraceListener(recorder);
        Console.SetOut(recorder);
        Console.SetError(recorder);
        Trace.Listeners.Add(traces);
        try
        {
            var lexq = new FakeLexq(new LexqClientOptions { BreakerThreshold = 3 }, Decides, Fails(400, "P-015"), Raw(401, ""), Drops, Drops, Hangs);
            foreach ((string ended, double deadline) in new[]
            {
                ("Decision", 15.0),
                ("Response 400 P-015 after 1 attempts", 15),
                ("Response 401 after 1 attempts", 15),
                ("Connection after 2 attempts", 15),
                ("Deadline after 2 attempts", 15),
                ("Timeout after 2 attempts", 60),
                ("BreakerOpen after 0 attempts", 15),
            })
            {
                Assert.Equal(ended, Ended(lexq.Execute(new() { Deadline = Seconds(deadline) })));
            }
            Assert.Equal("InvalidInput after 0 attempts", Ended(lexq.Execute(facts: new() { ["a"] = new object() })));
            lexq.Clock.Pass(Seconds(10));
            using var source = new CancellationTokenSource(Seconds(1), lexq.Clock);
            Assert.ThrowsAny<OperationCanceledException>(() => lexq.Execute(cancellationToken: source.Token));
        }
        finally
        {
            Trace.Listeners.Remove(traces);
            Console.SetOut(output);
            Console.SetError(errors);
        }
        Assert.Equal("", recorder.Written.ToString());
    }

    [Fact]
    public void TheFallbackGetsTheErrorAndGivesTheValue()
    {
        var lexq = new FakeLexq(Fails(400, "P-015"));
        LexqException? given = null;
        ExecuteResult<int> result = lexq.Clock.Run(lexq.Client.ExecuteAsync("g", new Dictionary<string, object?>(), error =>
        {
            given = error;
            return 7;
        }));
        Assert.Equal((Source.Fallback, 7, null, given), (result.Source, result.Value, result.Decision, result.Error));

        // The deadline does not cover the fallback.
        result = lexq.Clock.Run(lexq.Client.ExecuteAsync("g", new Dictionary<string, object?>(), async error =>
        {
            given = error;
            await Task.Delay(Seconds(60), lexq.Clock);
            return 8;
        }));
        Assert.Equal((Source.Fallback, 8, null, given), (result.Source, result.Value, result.Decision, result.Error));
        Assert.Equal(Seconds(60), lexq.Clock.Now);
    }

    [Fact]
    public void WhatTheFallbackThrowsEndsTheCall()
    {
        var lexq = new FakeLexq(Fails(400));
        var facts = new Dictionary<string, object?>();
        var failure = new FormatException();
        Assert.Same(failure, Assert.Throws<FormatException>(() => lexq.Clock.Run(lexq.Client.ExecuteAsync("g", facts, int (_) => throw failure))));
        Assert.Same(failure, Assert.Throws<FormatException>(() => lexq.Clock.Run(lexq.Client.ExecuteAsync("g", facts, async Task<int> (_) =>
        {
            await Task.Delay(Seconds(1), lexq.Clock);
            throw failure;
        }))));
        Assert.Throws<InvalidOperationException>(() => lexq.Clock.Run(lexq.Client.ExecuteAsync("g", facts, Task<int> (_) => null!)));
        Assert.IsType<LexqException>(Record.Exception(() => lexq.Clock.Run(lexq.Client.ExecuteAsync("g", facts, int (error) => throw error))));
    }

    [Fact]
    public void ATaskThatIsTheFallbacksValueEndsBeforeTheCall()
    {
        var lexq = new FakeLexq(Fails(400));
        var facts = new Dictionary<string, object?>();
        var failure = new FormatException();
        async Task FailAsync()
        {
            await Task.Delay(Seconds(1), lexq.Clock);
            throw failure;
        }
        // The value of each of these fallbacks is a task that fails.
        foreach (Func<Task<ExecuteResult<Task>>> call in new Func<Task<ExecuteResult<Task>>>[]
        {
            () => lexq.Client.ExecuteAsync("g", facts, _ => FailAsync()),
            () => lexq.Client.ExecuteAsync("g", facts, async _ => await FailAsync()),
            () => lexq.Client.ExecuteAsync("g", facts, async _ =>
            {
                await Task.Delay(Seconds(1), lexq.Clock);
                return FailAsync();
            }),
        })
        {
            Assert.Same(failure, Assert.Throws<FormatException>(() => lexq.Clock.Run(call())));
        }

        // When a generic method passes an async lambda on, the lambda's task is the value too.
        Task<ExecuteResult<T>> Execute<T>(Func<LexqException, T> fallback) => lexq.Client.ExecuteAsync("g", facts, fallback);
        Task<int> value = lexq.Clock.Run(Execute(async _ =>
        {
            await Task.Delay(Seconds(1), lexq.Clock);
            return 7;
        })).Value;
        Assert.True(value.IsCompletedSuccessfully);
        Assert.Equal(7, lexq.Clock.Run(value));
    }

    private static readonly Dictionary<string, (Responder Answer, double Seconds, int Sent)> s_cancellations = new()
    {
        ["before the call"] = (Decides, 0, 0),
        ["during an attempt"] = (Hangs, 1, 1),
        ["during a wait"] = (Fails(429, retryAfter: "5"), 1, 1),
    };

    public static TheoryData<string> Cancellations => [.. s_cancellations.Keys];

    [Theory]
    [MemberData(nameof(Cancellations))]
    public void ACanceledCallEndsWithoutTheFallback(string name)
    {
        (Responder answer, double seconds, int sent) = s_cancellations[name];
        var lexq = new FakeLexq(answer);
        using var source = new CancellationTokenSource(Seconds(seconds), lexq.Clock);
        Task<ExecuteResult<string>> call = lexq.Client.ExecuteAsync("g", new Dictionary<string, object?>(), string (_) => throw new InvalidOperationException("The fallback ran"), null, source.Token);
        var canceled = Assert.ThrowsAny<OperationCanceledException>(() => lexq.Clock.Run(call));
        Assert.Equal(source.Token, canceled.CancellationToken);
        Assert.True(call.IsCanceled);
        Assert.Equal(Seconds(seconds), lexq.Clock.Now);
        Assert.Equal(sent, lexq.Requests.Count);
    }

    [Fact]
    public void ACallCanceledBeforeItBeginsIsCanceledEvenWhenItsKeyIsRefused()
    {
        var lexq = new FakeLexq(Decides);
        Assert.ThrowsAny<OperationCanceledException>(() => lexq.Execute(new() { IdempotencyKey = "" }, cancellationToken: new CancellationToken(canceled: true)));
    }

    /// <summary>An answer that does something once it is read to its end.</summary>
    private sealed class Answer(string body, Action then) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(body))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = Read(buffer.Span);
            if (read == 0)
            {
                then();
            }
            return ValueTask.FromResult(read);
        }
    }

    [Fact]
    public void ADecisionThatArrivedCountsWhenTheCallIsCanceledAtTheSameTime()
    {
        ExecuteResult<string> Execute(string body)
        {
            using var source = new CancellationTokenSource();
            Responder answer = (_, _) => Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new Answer(body, source.Cancel)) });
            return new FakeLexq(answer).Execute(cancellationToken: source.Token);
        }
        Assert.Equal("Decision", Ended(Execute(ADecision)));
        // Any other answer leaves the call canceled.
        Assert.ThrowsAny<OperationCanceledException>(() => Execute("{}"));
    }

    [Fact]
    public void TheFactsAreReadBeforeTheCallReturnsItsTask()
    {
        var lexq = new FakeLexq(After(Seconds(1), Fails(503)), Decides);
        Dictionary<string, object?> facts = new() { ["a"] = 1 };
        Task<ExecuteResult<string>> call = lexq.Start(facts: facts);
        facts["a"] = 2;
        lexq.Clock.Run(call);
        Assert.Equal([/*lang=json*/ """{"facts":{"a":1}}""", """{"facts":{"a":1}}"""], lexq.Requests.Select(request => request.Body));
    }

    [Fact]
    public void AMistakeInTheCallingCodeThrowsAtOnce()
    {
        var lexq = new FakeLexq(Decides);
        var facts = new Dictionary<string, object?>();
        Task<ExecuteResult<string>> Call(string groupId, ExecuteOptions? options = null) =>
            lexq.Client.ExecuteAsync(groupId, facts, string (_) => throw new InvalidOperationException("The fallback ran"), options);

        Assert.Equal("fallback", Assert.Throws<ArgumentNullException>(() => { lexq.Client.ExecuteAsync("g", facts, (Func<LexqException, string>)null!); }).ParamName);
        Assert.Equal("fallback", Assert.Throws<ArgumentNullException>(() => { lexq.Client.ExecuteAsync("g", facts, (Func<LexqException, Task<string>>)null!); }).ParamName);
        Assert.Equal("facts", Assert.Throws<ArgumentNullException>(() => { lexq.Client.ExecuteAsync("g", null!, _ => ""); }).ParamName);
        Assert.Equal("groupId", Assert.Throws<ArgumentNullException>(() => { Call(null!); }).ParamName);
        foreach ((string groupId, string problem) in new[]
        {
            ("", "The group ID is empty"),
            (".", "The group ID cannot be \".\": in a URL it moves the request to another path"),
            ("..", "The group ID cannot be \"..\": in a URL it moves the request to another path"),
            ("a\ud800", "The group ID holds an unpaired surrogate, which a URL cannot carry"),
            ("\udc00\ud800", "The group ID holds an unpaired surrogate, which a URL cannot carry"),
        })
        {
            Assert.Equal($"{problem} (Parameter 'groupId')", Assert.Throws<ArgumentException>(() => { Call(groupId); }).Message);
        }
        foreach (TimeSpan deadline in new[] { TimeSpan.Zero, Seconds(-1), Timeout.InfiniteTimeSpan, TimeSpan.FromDays(1) + TimeSpan.FromTicks(1), TimeSpan.MaxValue })
        {
            var error = Assert.Throws<ArgumentOutOfRangeException>(() => { Call("g", new() { Deadline = deadline }); });
            Assert.Equal("Deadline must be more than 0 and at most 1 day (Parameter 'options')", error.Message);
        }
        Assert.Empty(lexq.Requests);
    }

    [Fact]
    public void ADisposedClientMakesNoCallAndEndsTheOnesItMade()
    {
        var lexq = new FakeLexq(After(Seconds(1), Fails(503)), Decides);
        Task<ExecuteResult<string>> call = lexq.Start();
        lexq.Client.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { lexq.Start(); });
        Assert.Equal("Decision", Ended(lexq.Clock.Run(call)));
        lexq.Client.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { lexq.Start(); });
    }
}
