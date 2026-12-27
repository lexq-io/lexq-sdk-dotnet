using static LexQ.Tests.Answers;

namespace LexQ.Tests;

public sealed class BreakerTests
{
    /// <summary>A client without retries, whose calls end as each test says.</summary>
    private sealed class Calls
    {
        private readonly FakeLexq _lexq;

        internal Calls(LexqClientOptions? options = null)
        {
            options ??= new();
            options.Retries = false;
            _lexq = new FakeLexq(options, Decides);
        }

        internal VirtualClock Clock => _lexq.Clock;

        internal int Sent => _lexq.Requests.Count;

        /// <summary>Makes calls that LexQ answers in this way. Each of them has to reach it.</summary>
        internal void Make(int count, Responder answer, ExecuteOptions? options = null)
        {
            for (int call = 0; call < count; call++)
            {
                int before = Sent;
                Clock.Run(Start(answer, options));
                Assert.True(Sent > before, "The call did not reach LexQ");
            }
        }

        internal Task<ExecuteResult<string>> Start(Responder answer, ExecuteOptions? options = null, CancellationToken cancellationToken = default)
        {
            _lexq.Responders = [answer];
            return _lexq.Start(options, cancellationToken: cancellationToken);
        }

        /// <summary>Makes a call that the client does not send.</summary>
        internal ExecuteResult<string> MakeUnsent(ExecuteOptions? options = null, Dictionary<string, object?>? facts = null)
        {
            int before = Sent;
            ExecuteResult<string> result = _lexq.Execute(options, facts);
            Assert.Equal(before, Sent);
            return result;
        }

        internal void ExpectOpen() => Assert.Equal("BreakerOpen after 0 attempts", Ended(MakeUnsent()));
    }

    [Fact]
    public void ItOpensAfterCountedCallsInARow()
    {
        var calls = new Calls();
        calls.Make(4, Fails(503));
        calls.Make(1, Decides);
        calls.Make(5, Fails(503));
        LexqException error = calls.MakeUnsent().Error!;
        Assert.Equal((Reason.BreakerOpen, "The circuit breaker is open, so the call did not reach LexQ"), (error.Reason, error.Message));
        Assert.NotNull(error.IdempotencyKey);
        calls.Clock.Pass(Seconds(10) - TimeSpan.FromTicks(1));
        calls.ExpectOpen();
        calls.Clock.Pass(TimeSpan.FromTicks(1));
        calls.Make(1, Decides);
        calls.Make(4, Fails(503));
        calls.Make(1, Decides);
    }

    [Fact]
    public void ItCountsCallsAndNotAttempts()
    {
        var calls = new Calls(new() { BreakerThreshold = 2 });
        calls.Make(2, Fails(503), new() { Retries = true });
        Assert.Equal(8, calls.Sent);
        calls.ExpectOpen();
    }

    private static readonly Dictionary<string, Responder> s_counted = new()
    {
        ["a deadline"] = Hangs,
        ["a lost connection"] = Drops,
        ["a 500"] = Fails(500, "C-004"),
        ["a 599"] = Raw(599, ""),
        ["a 502 that is HTML"] = Raw(502, "<html>"),
        ["a 503 with SUCCESS"] = Raw(503, ADecision),
        ["a 500 with I-002"] = Fails(500, "I-002"),
        ["a 500 with B-008"] = Fails(500, "B-008"),
        ["a 500 with P-0031"] = Fails(500, "P-0031"),
        ["a 500 with p-003"] = Fails(500, "p-003"),
        ["a 500 without a code"] = Raw(500, """{"result":"ERROR"}"""),
    };

    public static TheoryData<string> Counted => [.. s_counted.Keys];

    [Theory]
    [MemberData(nameof(Counted))]
    public void WhatCounts(string name)
    {
        var calls = new Calls(new() { BreakerThreshold = 2 });
        calls.Make(2, s_counted[name]);
        calls.ExpectOpen();
    }

    [Fact]
    public void ATimeoutCounts()
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        calls.Make(1, Hangs, new() { Retries = true, Deadline = Seconds(60) });
        calls.ExpectOpen();
    }

    private static readonly Dictionary<string, Responder> s_resets = new()
    {
        ["a decision"] = Decides,
        ["P-003"] = Fails(500, "P-003"),
        ["P-003 on a 503"] = Fails(503, "P-003"),
        ["a 400"] = Fails(400, "P-015"),
        ["a 429"] = Fails(429, "C-007"),
        ["I-002"] = Fails(409, "I-002"),
        ["a redirect"] = Raw(302, ""),
        ["a 200 that is not JSON"] = Raw(200, "<html>"),
        ["a 600"] = Raw(600, ""),
    };

    public static TheoryData<string> Resets => [.. s_resets.Keys];

    [Theory]
    [MemberData(nameof(Resets))]
    public void WhatSetsTheCountBackToZero(string name)
    {
        var calls = new Calls(new() { BreakerThreshold = 2 });
        for (int round = 0; round < 3; round++)
        {
            calls.Make(1, Fails(503));
            calls.Make(1, s_resets[name]);
        }
    }

    [Fact]
    public void ACallThatSendsNothingLeavesTheCountAlone()
    {
        var calls = new Calls(new() { BreakerThreshold = 2 });
        void SendNothing() => Assert.Equal("InvalidInput after 0 attempts", Ended(calls.MakeUnsent(facts: new() { ["a"] = new object() })));
        calls.Make(1, Fails(503));
        SendNothing();
        // It neither added to the count nor set it back to zero.
        calls.Make(1, Fails(503));
        calls.ExpectOpen();
        // Nor does such a call use up the trial.
        calls.Clock.Pass(Seconds(10));
        SendNothing();
        calls.Make(3, Decides);
    }

    [Fact]
    public void ACallThatRunsOutOfTimeBeforeItsFirstAttemptLeavesTheCountAlone()
    {
        var lexq = new FakeLexq(new LexqClientOptions { BreakerThreshold = 2, Retries = false }, Fails(503));
        Assert.Equal("Response 503 after 1 attempts", Ended(lexq.Execute()));
        // The clock moves while the client reads the facts of the call.
        var facts = new Dictionary<string, object?> { ["a"] = new TimeTakingList(() => lexq.Clock.Pass(Seconds(15))) };
        Assert.Equal("Deadline after 0 attempts", Ended(lexq.Execute(facts: facts)));
        // The breaker is still closed, and the next failure is the second.
        Assert.Equal("Response 503 after 1 attempts", Ended(lexq.Execute()));
        Assert.Equal("BreakerOpen after 0 attempts", Ended(lexq.Execute()));
    }

    private sealed class TimeTakingList(Action pass) : System.Collections.ArrayList
    {
        public override System.Collections.IEnumerator GetEnumerator()
        {
            pass();
            return base.GetEnumerator();
        }
    }

    [Fact]
    public void ARefusedRequestIsNamedAsOneWhileTheBreakerIsOpen()
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        calls.Make(1, Fails(503));
        Assert.Equal("InvalidInput after 0 attempts", Ended(calls.MakeUnsent(new() { IdempotencyKey = "" })));
    }

    private static readonly Dictionary<string, (Responder Answer, bool Closes)> s_trials = new()
    {
        ["a decision closes the breaker"] = (Decides, true),
        ["an answer that does not count closes it"] = (Fails(400, "P-015"), true),
        ["P-003 closes it"] = (Fails(500, "P-003"), true),
        ["a counted failure opens it again"] = (Fails(503), false),
        ["a deadline opens it again"] = (Hangs, false),
    };

    public static TheoryData<string> Trials => [.. s_trials.Keys];

    [Theory]
    [MemberData(nameof(Trials))]
    public void TheTrial(string name)
    {
        (Responder answer, bool closes) = s_trials[name];
        var calls = new Calls(new() { BreakerThreshold = 2, BreakerCooldown = Seconds(5) });
        calls.Make(2, Fails(503));
        calls.ExpectOpen();
        calls.Clock.Pass(Seconds(5));
        // The trial takes a second, in which other calls get the fallback.
        Task<ExecuteResult<string>> trial = calls.Start(After(Seconds(1), answer), new() { Deadline = Seconds(2) });
        calls.ExpectOpen();
        calls.Clock.Run(trial);
        Assert.Equal(3, calls.Sent);
        if (closes)
        {
            // Closed, the breaker counts from zero.
            calls.Make(1, Fails(503));
            calls.Make(1, Decides);
            return;
        }
        // The cool-down starts over when the trial ends.
        calls.Clock.Pass(Seconds(5) - TimeSpan.FromTicks(1));
        calls.ExpectOpen();
        calls.Clock.Pass(TimeSpan.FromTicks(1));
        calls.Make(1, Decides);
    }

    [Fact]
    public void TheTrialGoesThroughWithItsRetries()
    {
        var lexq = new FakeLexq(new LexqClientOptions { BreakerThreshold = 1 }, Fails(503), Fails(503), Decides);
        lexq.Execute(new() { Retries = false });
        lexq.Clock.Pass(Seconds(10));
        Assert.Equal("Decision", Ended(lexq.Execute()));
        Assert.Equal(3, lexq.Requests.Count);
    }

    [Fact]
    public void OnlyOneOfManyCallsAtOnceIsTheTrial()
    {
        var clock = new VirtualClock();
        var breaker = new Breaker(1, Seconds(1), clock);
        breaker.Leave(breaker.Enter()!.Value, BreakerNote.Failed);
        for (int round = 0; round < 1000; round++)
        {
            clock.Pass(Seconds(1));
            int trials = 0;
            Parallel.For(0, 8, _ => Interlocked.Add(ref trials, breaker.Enter() is null ? 0 : 1));
            Assert.Equal(1, trials);
            breaker.Leave(new Breaker.Ticket(IsTrial: true), BreakerNote.Failed);
        }
    }

    [Fact]
    public void ACanceledTrialIsFreeForTheNextCall()
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        calls.Make(1, Fails(503));
        calls.Clock.Pass(Seconds(10));
        using var source = new CancellationTokenSource(Seconds(1), calls.Clock);
        Assert.ThrowsAny<OperationCanceledException>(() => calls.Clock.Run(calls.Start(Hangs, cancellationToken: source.Token)));
        calls.Make(2, Decides);
    }

    [Fact]
    public void ACanceledCallLeavesTheCountAlone()
    {
        var calls = new Calls(new() { BreakerThreshold = 2 });
        calls.Make(1, Fails(503));
        using var source = new CancellationTokenSource(Seconds(1), calls.Clock);
        Assert.ThrowsAny<OperationCanceledException>(() => calls.Clock.Run(calls.Start(Hangs, cancellationToken: source.Token)));
        calls.Make(1, Fails(503));
        calls.ExpectOpen();
    }

    [Fact]
    public void ACallCanceledBeforeItBeginsIsCanceledEvenWhenTheBreakerIsOpen()
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        calls.Make(1, Fails(503));
        calls.ExpectOpen();
        Assert.ThrowsAny<OperationCanceledException>(() => calls.Clock.Run(calls.Start(Decides, cancellationToken: new CancellationToken(canceled: true))));
    }

    public static TheoryData<string> Endings => ["a decision", "a counted failure", "a cancellation"];

    /// <summary>Starts a call that takes some time and ends in this way, and then opens the breaker.</summary>
    private static Task StartEarlier(Calls calls, TimeSpan takes, string ending)
    {
        var source = new CancellationTokenSource();
        Responder answer = After(takes, ending == "a decision" ? Decides : Fails(503));
        if (ending == "a cancellation")
        {
            answer = Hangs;
            calls.Clock.After(takes, source.Cancel);
        }
        Task earlier = calls.Start(answer, new() { Deadline = Seconds(60) }, source.Token);
        calls.Make(1, Fails(503));
        return earlier;
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public void AnEarlierCallThatEndsInTheCooldownChangesNothing(string ending)
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        Task earlier = StartEarlier(calls, Seconds(4), ending);
        calls.Clock.Pass(Seconds(4));
        Assert.True(earlier.IsCompleted);
        calls.ExpectOpen();
        calls.Clock.Pass(Seconds(6) - TimeSpan.FromTicks(1));
        calls.ExpectOpen();
        calls.Clock.Pass(TimeSpan.FromTicks(1));
        calls.Make(1, Decides);
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public void AnEarlierCallThatEndsDuringTheTrialLetsNoOtherTrialIn(string ending)
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        Task earlier = StartEarlier(calls, Seconds(12), ending);
        calls.Clock.Pass(Seconds(10));
        Task<ExecuteResult<string>> trial = calls.Start(After(Seconds(5), Decides));
        calls.Clock.Pass(Seconds(2));
        Assert.True(earlier.IsCompleted);
        calls.ExpectOpen();
        Assert.Equal("Decision", Ended(calls.Clock.Run(trial)));
        calls.Make(1, Decides);
    }

    [Fact]
    public void EachClientHasItsOwn()
    {
        var calls = new Calls(new() { BreakerThreshold = 1 });
        calls.Make(1, Fails(503));
        calls.ExpectOpen();
        new Calls(new() { BreakerThreshold = 1 }).Make(1, Decides);
    }

    [Fact]
    public void ItCanBeTurnedOff() => new Calls(new() { Breaker = false, BreakerThreshold = 1 }).Make(20, Fails(503));
}
