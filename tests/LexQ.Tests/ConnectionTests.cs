using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using static LexQ.Tests.Answers;
using static LexQ.Tests.RawServer;

namespace LexQ.Tests;

public sealed class ConnectionTests
{
    private static readonly Dictionary<string, object?> s_noFacts = [];

    private static Task<ExecuteResult<string>> CallAsync(LexqClient client, ExecuteOptions? options = null, CancellationToken cancellationToken = default) =>
        client.ExecuteAsync("g", s_noFacts, _ => "fallback", options, cancellationToken);

    /// <summary>Lets the requests go on once a number of them have arrived.</summary>
    private sealed class Meeting(int size)
    {
        private readonly TaskCompletionSource _everyone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        internal Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == size)
            {
                _everyone.SetResult();
            }
            return _everyone.Task;
        }

        /// <summary>Returns once that many have arrived, and counts no one.</summary>
        internal Task EveryoneAsync() => _everyone.Task;
    }

    [Fact]
    public async Task CallsOneAfterAnotherShareAConnection()
    {
        string[] answers = [Http(200, ADecision, "Set-Cookie: a=b"), Http(400, """{"result":"ERROR","errorCode":"P-015"}"""), Http(302, "", "Location: /elsewhere"), Http(503, ""), Http(200, ADecision)];
        int next = 0;
        using var server = new RawServer(request => request.AnswerAsync(answers[next++]));
        using LexqClient client = server.Connect();
        for (int call = 0; call < 4; call++)
        {
            await CallAsync(client);
        }
        Assert.Equal((5, 1), (server.Requests.Count, server.Connections));
        Assert.All(server.Requests, request => Assert.Null(request.Header("Cookie")));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectIsNotFollowed(int status)
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(status, "", "Location: /elsewhere")));
        using LexqClient client = server.Connect();
        ExecuteResult<string> result = await CallAsync(client);
        Assert.Equal((Reason.Response, status, 1), (result.Error!.Reason, result.Error.Status, server.Requests.Count));
    }

    [Theory]
    [InlineData("https://api.lexq.io", true)]
    [InlineData("http://localhost", false)]
    [InlineData("http://LOCALHOST:8080", false)]
    [InlineData("HTTP://127.0.0.1", false)]
    [InlineData("http://[::1]", false)]
    public void HowTheHandlerOfAConnectionIsSet(string baseUrl, bool usesProxy)
    {
        var fake = new FakeLexq(new LexqClientOptions { BaseUrl = baseUrl }, Decides);
        fake.Execute();
        SocketsHttpHandler handler = Assert.Single(fake.Handlers);
        Assert.Equal((usesProxy, Seconds(30)), (handler.UseProxy, handler.PooledConnectionIdleTimeout));
        // The system picks the versions of TLS.
        Assert.Equal(SslProtocols.None, handler.SslOptions.EnabledSslProtocols);
    }

    [Fact]
    public async Task AConnectionOutlivesTheAttemptThatOpenedIt()
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect();
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        // The timeout of the attempt and the deadline of its call pass.
        server.Clock.Leap(Seconds(20));
        await Task.Delay(Ms(100));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task TheTimeoutCoversTheWholeBody()
    {
        var clock = new LeapClock();
        using var server = new RawServer(async request =>
        {
            await request.AnswerAsync("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n");
            // A byte every second, so the body would come for a thousand of them.
            for (int sent = 0; sent < 1000; sent++)
            {
                await request.AnswerAsync(" ");
                await Task.Delay(Ms(10));
                clock.Leap(Seconds(1));
            }
            return true;
        })
        { Clock = clock };
        using LexqClient client = server.Connect(new() { Retries = false });
        Assert.Equal("Deadline after 1 attempts", Ended(await CallAsync(client)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAttemptThatEndsEarlyClosesItsConnection(bool isCanceled)
    {
        var closed = new TaskCompletionSource();
        var clock = new LeapClock();
        using var source = new CancellationTokenSource();
        using var server = new RawServer(async request =>
        {
            if (isCanceled)
            {
                await source.CancelAsync();
            }
            else
            {
                clock.Leap(Seconds(15));
            }
            await request.WaitForCloseAsync();
            closed.SetResult();
            return false;
        })
        { Clock = clock };
        using LexqClient client = server.Connect(new() { Retries = false });
        Task<ExecuteResult<string>> call = CallAsync(client, cancellationToken: source.Token);
        if (isCanceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
        else
        {
            Assert.Equal("Deadline after 1 attempts", Ended(await call));
        }
        await closed.Task.WaitAsync(Seconds(30));
    }

    [Fact]
    public async Task AFailedAttemptIsMadeAgainOnAnotherConnection()
    {
        // The first connection gets no answer as a new one, and the second none after its first.
        int next = 0;
        var clock = new LeapClock();
        using var server = new RawServer(async request =>
        {
            if (next++ % 2 == 1)
            {
                return await request.AnswerAsync(Http(200, ADecision));
            }
            clock.Leap(Seconds(10));
            await request.WaitForCloseAsync();
            return false;
        })
        { Clock = clock };
        using LexqClient client = server.Connect();
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((4, 3), (server.Requests.Count, server.Connections));
    }

    [Fact]
    public async Task TheHandlerSendsNoAttemptOfItsOwn()
    {
        // The first request on each connection gets an answer, and the second ends the connection.
        var known = new HashSet<int>();
        using var server = new RawServer(async request => known.Add(request.Connection) && await request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect(new() { Retries = false });
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        ExecuteResult<string> result = await CallAsync(client);
        Assert.Equal("Connection after 1 attempts", Ended(result));
        Assert.Equal("Could not reach LexQ: ResponseEnded", result.Error!.Message);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{", true)]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: other\r\n\r\n", false)]
    public async Task AfterAKeptConnectionFailsTheRetryTakesANewOne(string lastWords, bool timesOut)
    {
        var both = new Meeting(2);
        int silent = 0;
        var clock = new LeapClock();
        using var server = new RawServer(async request =>
        {
            if (request.Connection <= Volatile.Read(ref silent))
            {
                // As when a network device drops the connections it tracks without closing them.
                await request.AnswerAsync(lastWords);
                if (timesOut)
                {
                    await Task.Delay(Ms(50));
                    clock.Leap(Seconds(10));
                }
                await request.WaitForCloseAsync();
                return false;
            }
            await both.ArriveAsync();
            return await request.AnswerAsync(Http(200, ADecision));
        })
        { Clock = clock };
        using LexqClient client = server.Connect();
        await Task.WhenAll(CallAsync(client), CallAsync(client));
        Volatile.Write(ref silent, 2);
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((4, 3), (server.Requests.Count, server.Connections));
        // The client closed the one that failed, and the one that no call was using.
        await server.HasOpenAsync(1);
    }

    [Fact]
    public async Task WhileOtherCallsGetAnswersTheRetryTakesNoLostConnection()
    {
        var together = new Meeting(3);
        Dictionary<string, TaskCompletionSource> arrived = new() { ["1"] = new(), ["2"] = new(), ["lost"] = new() }, over = new() { ["1"] = new(), ["2"] = new(), ["lost"] = new() };
        using var server = new RawServer(async request =>
        {
            if (request.Header("Idempotency-Key") is not { Length: < 5 } call)
            {
                await together.ArriveAsync();
            }
            else if (call != "lost" || request.Connection <= 3)
            {
                arrived[call].TrySetResult();
                await over[call].Task;
                if (call == "lost")
                {
                    // As when a network device drops the connections that no call is using.
                    return false;
                }
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(CallAsync(client), CallAsync(client), CallAsync(client));
        Task<ExecuteResult<string>> first = CallAsync(client, new() { IdempotencyKey = "1" });
        await arrived["1"].Task;
        Task<ExecuteResult<string>> lost = CallAsync(client, new() { IdempotencyKey = "lost" });
        await arrived["lost"].Task;
        over["1"].SetResult();
        Assert.Equal("Decision", Ended(await first));
        // This call uses the connection that just brought an answer, so the retry cannot.
        Task<ExecuteResult<string>> second = CallAsync(client, new() { IdempotencyKey = "2" });
        await arrived["2"].Task;
        over["lost"].SetResult();
        Assert.Equal("Decision", Ended(await lost));
        over["2"].SetResult();
        Assert.Equal("Decision", Ended(await second));
        Assert.Equal((7, 4), (server.Requests.Count, server.Connections));
    }

    [Fact]
    public async Task AConnectionThatBroughtAnAnswerSinceTheLostAttemptBeganStaysOpen()
    {
        var all = new Meeting(3);
        var arrived = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            switch (request.Header("Idempotency-Key"))
            {
                case "slow":
                    arrived.SetResult();
                    await request.WaitForCloseAsync();
                    return false;
                case "wrong":
                    return await request.AnswerAsync(Http(400, """{"result":"ERROR","errorCode":"P-015"}"""));
                default:
                    await all.ArriveAsync();
                    return await request.AnswerAsync(Http(200, ADecision));
            }
        });
        using LexqClient client = server.Connect(new() { Retries = false });
        await Task.WhenAll(CallAsync(client), CallAsync(client), CallAsync(client));
        Task<ExecuteResult<string>> slow = CallAsync(client, new() { IdempotencyKey = "slow" });
        await arrived.Task;
        // Any answer shows that a connection works, not only a decision.
        Assert.Equal("Response 400 P-015 after 1 attempts", Ended(await CallAsync(client, new() { IdempotencyKey = "wrong" })));
        server.Clock.Leap(Seconds(15));
        Assert.Equal("Deadline after 1 attempts", Ended(await slow));
        // The third connection has brought no answer since.
        await server.HasOpenAsync(1);
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((6, 3), (server.Requests.Count, server.Connections));
    }

    [Theory]
    [InlineData("closes", false)]
    [InlineData("closes", true)]
    [InlineData("says nothing", false)]
    [InlineData("says nothing", true)]
    [InlineData("changes the protocol", false)]
    [InlineData("changes the protocol", true)]
    public async Task AfterAConnectionFailsTheRetryDoesNotTrustALateAnswerOnAnother(string how, bool areKept)
    {
        var together = new Meeting(2);
        var arrived = new TaskCompletionSource();
        var answered = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            switch (request.Header("Idempotency-Key"))
            {
                case "together":
                    await together.ArriveAsync();
                    break;
                case "lost" when arrived.TrySetResult():
                    // As when a network device drops both connections right after the answer on the other.
                    await answered.Task;
                    if (how != "closes")
                    {
                        await request.AnswerAsync(how == "says nothing" ? "" : "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: other\r\n\r\n");
                        await request.WaitForCloseAsync();
                    }
                    return false;
                default:
                    break;
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        if (areKept)
        {
            await Task.WhenAll(CallAsync(client, new() { IdempotencyKey = "together" }), CallAsync(client, new() { IdempotencyKey = "together" }));
        }
        Task<ExecuteResult<string>> lost = CallAsync(client, new() { IdempotencyKey = "lost" });
        await arrived.Task;
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        answered.SetResult();
        if (how == "says nothing")
        {
            server.Clock.Leap(Seconds(10));
        }
        Assert.Equal("Decision", Ended(await lost));
        Assert.Equal((areKept ? 5 : 3, 3), (server.Requests.Count, server.Connections));
        await server.HasOpenAsync(2);
    }

    [Fact]
    public async Task ARequestThatDoesNotGoOutWholeLosesItsConnection()
    {
        var arrived = new TaskCompletionSource();
        var over = new TaskCompletionSource();
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)))
        {
            First = async stream =>
            {
                await stream.ReadExactlyAsync(new byte[1]);
                arrived.SetResult();
                await over.Task;
            },
        };
        using LexqClient client = server.Connect();
        // More than the buffers of both sockets hold.
        var facts = new Dictionary<string, object?> { ["pad"] = new string('x', 20_000_000) };
        Task<ExecuteResult<string>> lost = client.ExecuteAsync("g", facts, _ => "fallback");
        await arrived.Task;
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        server.Clock.Leap(Seconds(10));
        Assert.Equal("Decision", Ended(await lost));
        Assert.Equal((2, 3), (server.Requests.Count, server.Connections));
        over.SetResult();
    }

    [Theory]
    [InlineData(new[] { 502 }, "", 2)]
    [InlineData(new[] { 504 }, "", 2)]
    [InlineData(new[] { 503 }, "", 1)]
    [InlineData(new[] { 502 }, """{"result":"ERROR","errorCode":"I-002"}""", 1)]
    [InlineData(new[] { 503, 502 }, "", 2)]
    public async Task AfterA502OrA504TheNextAttemptOpensAConnection(int[] statuses, string body, int connections)
    {
        int next = 0;
        using var server = new RawServer(request => request.AnswerAsync(next < statuses.Length ? Http(statuses[next++], body) : Http(200, ADecision)));
        using LexqClient client = server.Connect();
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((statuses.Length + 1, connections), (server.Requests.Count, server.Connections));
        await server.HasOpenAsync(connections);
    }

    [Fact]
    public async Task A502LeavesTheOtherConnectionsOpen()
    {
        var together = new Meeting(2);
        int alone = 0;
        using var server = new RawServer(async request =>
        {
            if (request.Header("Idempotency-Key") == "alone")
            {
                return await request.AnswerAsync(alone++ == 0 ? Http(502, "") : Http(200, ADecision));
            }
            await together.ArriveAsync();
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(CallAsync(client), CallAsync(client));
        Assert.Equal("Decision", Ended(await CallAsync(client, new() { IdempotencyKey = "alone" })));
        Assert.Equal((4, 3), (server.Requests.Count, server.Connections));
        // Three calls at once need no other connection than these three.
        together = new Meeting(3);
        await Task.WhenAll(CallAsync(client), CallAsync(client), CallAsync(client));
        Assert.Equal((7, 3), (server.Requests.Count, server.Connections));
    }

    // The connection that brought the 503 works, but another call can take that one first.
    [Fact]
    public async Task AfterAConnectionFailsEachLaterAttemptOfTheCallOpensOne()
    {
        int next = 0;
        using var server = new RawServer(async request => next++ switch
        {
            1 => false,
            2 => await request.AnswerAsync(Http(503, "")),
            _ => await request.AnswerAsync(Http(200, ADecision)),
        });
        using LexqClient client = server.Connect();
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((4, 3), (server.Requests.Count, server.Connections));
    }

    [Fact]
    public async Task AFailureOnANewConnectionLeavesTheKeptOnesOpen()
    {
        var together = new Meeting(2);
        var arrived = new TaskCompletionSource();
        var answered = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            switch (request.Header("Idempotency-Key"))
            {
                case "together":
                    await together.ArriveAsync();
                    break;
                case "lost":
                    arrived.TrySetResult();
                    await answered.Task;
                    return false;
                default:
                    break;
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(CallAsync(client, new() { IdempotencyKey = "together" }), CallAsync(client, new() { IdempotencyKey = "together" }));
        // The first attempt of this call loses a kept connection, and its retry loses a new one.
        Task<ExecuteResult<string>> lost = CallAsync(client, new() { IdempotencyKey = "lost" });
        await arrived.Task;
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        answered.SetResult();
        Assert.Equal("Connection after 2 attempts", Ended(await lost));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((6, 3), (server.Requests.Count, server.Connections));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNoConnectionOpensTheRetryTakesAKeptOne(bool hadOneBefore)
    {
        // The attempt before the one without a connection can have had one of its own.
        int connections = hadOneBefore ? 2 : 1, requests = 0, lookups = 0;
        var tried = new TaskCompletionSource();
        Task<ExecuteResult<string>>? first = null;
        using var server = new RawServer(async request =>
        {
            if (Interlocked.Increment(ref requests) == 2 && hadOneBefore)
            {
                return await request.AnswerAsync(Http(503, "", "Connection: close"));
            }
            await tried.Task;
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect(lookUp: async _ =>
        {
            if (Interlocked.Increment(ref lookups) <= connections)
            {
                return [IPAddress.Loopback];
            }
            // As when no name server answers, which takes a while to notice.
            tried.TrySetResult();
            await first!;
            throw new SocketException((int)SocketError.TryAgain);
        });
        first = CallAsync(client);
        while (Volatile.Read(ref requests) == 0)
        {
            await Task.Delay(Ms(1));
        }
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((connections + 1, connections, connections + 1), (server.Requests.Count, server.Connections, lookups));
    }

    [Theory]
    [InlineData("LexQ closed it")]
    [InlineData("the last answer said that it closes")]
    [InlineData("it is 5 minutes old")]
    public async Task AClosedConnectionIsPassedOver(string why)
    {
        Dictionary<string, TaskCompletionSource> arrived = new() { ["1"] = new(), ["2"] = new() }, over = new() { ["1"] = new(), ["2"] = new() };
        bool isDown = false;
        Socket? oldest = null;
        using var server = new RawServer(async request =>
        {
            string call = request.Header("Idempotency-Key")!;
            if (!arrived.TryGetValue(call, out TaskCompletionSource? arrival))
            {
                return await request.AnswerAsync(Http(200, ADecision));
            }
            arrival.SetResult();
            await over[call].Task;
            string[] headers = call == "1" && why.StartsWith("the last", StringComparison.Ordinal) ? ["Connection: close"] : [];
            await request.AnswerAsync(Http(200, ADecision, headers));
            return call != "1" || !why.StartsWith("LexQ", StringComparison.Ordinal);
        });
        using LexqClient client = server.Connect(
            change: handler =>
            {
                Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
                handler.ConnectCallback = async (context, cancellationToken) =>
                {
                    Stream stream = await connect(context, cancellationToken);
                    oldest ??= ((NetworkStream)stream).Socket;
                    return stream;
                };
            },
            lookUp: _ => isDown
                ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain))
                : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        // The first connection still takes a request when it is 4 minutes old.
        server.Clock.Leap(TimeSpan.FromMinutes(4));
        Task<ExecuteResult<string>> first = CallAsync(client, new() { IdempotencyKey = "1" });
        await arrived["1"].Task;
        Task<ExecuteResult<string>> second = CallAsync(client, new() { IdempotencyKey = "2" });
        await arrived["2"].Task;
        over["2"].SetResult();
        Assert.Equal("Decision", Ended(await second));
        over["1"].SetResult();
        Assert.Equal("Decision", Ended(await first));
        switch (why)
        {
            case "it is 5 minutes old":
                server.Clock.Leap(TimeSpan.FromMinutes(1));
                break;
            case "LexQ closed it":
                // The end of the connection arrives after the answer, and can take a while.
                while (!oldest!.Poll(0, SelectMode.SelectRead))
                {
                    await Task.Delay(Ms(1));
                }
                break;
            default:
                await server.HasOpenAsync(1);
                break;
        }
        // Were the client to open a connection in its place, this call would get no decision.
        isDown = true;
        Assert.Equal("Decision", Ended(await CallAsync(client, new() { Retries = false })));
        Assert.Equal((4, 2, 2), (server.Requests.Count, server.Connections, server.Requests.Last().Connection));
        await server.HasOpenAsync(1);
    }

    // How much of the other answer is there when the next call starts: a part of the header of its TLS
    // record, the whole header, more, and all of it.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public async Task AnAnswerThatNoRequestAskedForReachesNoCall(int part)
    {
        using var server = new RawServer(async request =>
        {
            // Longer than 255 bytes, so that both bytes that hold the length of its record count.
            string AnswerWith(string traceId) => Http(200, ADecision.Replace("trace-1", traceId, StringComparison.Ordinal).PadRight(1000));
            List<byte> rest = request.Wire.Held ?? [], held = request.Wire.Held = [];
            await request.AnswerAsync(AnswerWith(request.Header("Idempotency-Key")!));
            int own = held.Count;
            await request.AnswerAsync(AnswerWith("unasked"));
            // The part goes out in one piece with the answer to the request, so the client has read it by
            // the time the call ends. The rest follows once the next request is there.
            int now = own + Math.Min(part, held.Count - own);
            request.Wire.Held = null;
            await request.Wire.WriteAsync((byte[])[.. rest, .. held[..now]]);
            request.Wire.Held = held[now..];
            return true;
        })
        { Certificate = Certificates.Server };
        using LexqClient client = server.Connect(new() { Retries = false }, Certificates.Trust);
        foreach (string key in new[] { "1", "2", "3" })
        {
            Assert.Equal(key, (await CallAsync(client, new() { IdempotencyKey = key })).Decision?.TraceId);
        }
        Assert.Equal(3, server.Connections);
    }

    [Theory]
    [InlineData("LexQ closes the connection, and the new one breaks")]
    [InlineData("the attempt runs out of time before its request goes out")]
    public async Task AFailureThatNoKeptConnectionCausedLeavesTheOthersOpen(string why)
    {
        bool closes = why.StartsWith("LexQ", StringComparison.Ordinal);
        var arrived = new TaskCompletionSource();
        var answered = new TaskCompletionSource();
        var closing = new TaskCompletionSource();
        var closed = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            switch (request.Header("Idempotency-Key"))
            {
                case "last":
                    arrived.SetResult();
                    await answered.Task;
                    await request.AnswerAsync(Http(200, ADecision));
                    await closing.Task;
                    await request.Stream.DisposeAsync();
                    closed.SetResult();
                    return false;
                case "lost":
                    return false;
                default:
                    return await request.AnswerAsync(Http(200, ADecision));
            }
        });
        using LexqClient client = server.Connect(new() { Retries = false }, before: async (request, cancellationToken) =>
        {
            if (request.Headers.GetValues("Idempotency-Key").Single() != "lost")
            {
                return;
            }
            if (closes)
            {
                closing.SetResult();
                await closed.Task;
                await Task.Delay(Ms(50), cancellationToken);
            }
            else
            {
                server.Clock.Leap(Seconds(15));
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        });
        // The first connection brings the last answer, so the next call takes it.
        Task<ExecuteResult<string>> last = CallAsync(client, new() { IdempotencyKey = "last" });
        await arrived.Task;
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        answered.SetResult();
        Assert.Equal("Decision", Ended(await last));
        Assert.Equal($"{(closes ? "Connection" : "Deadline")} after 1 attempts", Ended(await CallAsync(client, new() { IdempotencyKey = "lost" })));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((closes ? 3 : 2, 2), (server.Connections, server.Requests.Last().Connection));
    }

    /// <summary>Runs an action each time that the client starts to open a connection.</summary>
    private static Action<SocketsHttpHandler> AtEachOpening(Action started) => handler =>
    {
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
        handler.ConnectCallback = (context, cancellationToken) =>
        {
            ValueTask<Stream> opening = connect(context, cancellationToken);
            started();
            return opening;
        };
    };

    [Fact]
    public async Task ConnectionsThatOpenTogetherShareALookup()
    {
        const int Calls = 5;
        var hosts = new ConcurrentQueue<string>();
        var addresses = new TaskCompletionSource<IPAddress[]>();
        var all = new Meeting(Calls);
        var another = new TaskCompletionSource();
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision, "Connection: close")));
        using LexqClient client = server.Connect(
            change: AtEachOpening(() => _ = all.ArriveAsync()),
            lookUp: host =>
            {
                hosts.Enqueue(host);
                if (host == "localhost")
                {
                    another.TrySetResult();
                }
                return addresses.Task;
            },
            before: (request, _) =>
            {
                if (request.Headers.GetValues("Idempotency-Key").Single() == "elsewhere")
                {
                    // As when the system names another proxy than before.
                    request.RequestUri = new UriBuilder(request.RequestUri!) { Host = "localhost" }.Uri;
                }
                return Task.CompletedTask;
            });
        List<Task<ExecuteResult<string>>> calls = [.. Enumerable.Range(0, Calls).Select(_ => CallAsync(client))];
        await all.EveryoneAsync();
        Assert.Equal(["127.0.0.1"], hosts);
        calls.Add(CallAsync(client, new() { IdempotencyKey = "elsewhere" }));
        await another.Task.WaitAsync(Seconds(30));
        // The server has no socket for IPv6, so each connection gets to the second address.
        addresses.SetResult([IPAddress.IPv6Loopback, IPAddress.Loopback]);
        Assert.All(await Task.WhenAll(calls), result => Assert.Equal("Decision", Ended(result)));
        Assert.Equal(Calls + 1, server.Connections);
        // A connection that opens later looks the host up again, because LexQ may have moved.
        Assert.Equal("Decision", Ended(await CallAsync(client, new() { IdempotencyKey = "elsewhere" })));
        Assert.Equal(["127.0.0.1", "localhost", "localhost"], hosts);
    }

    [Fact]
    public async Task AFailedLookupIsNotUsedAgain()
    {
        int lookups = 0;
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect(lookUp: _ => ++lookups == 1
            ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain))
            : Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((2, 1), (lookups, server.Connections));
    }

    [Fact]
    public async Task AnAttemptEndsOnTimeWhileALookupGoesOn()
    {
        var addresses = new TaskCompletionSource<IPAddress[]>();
        var clock = new LeapClock();
        int opening = 0, lookups = 0;
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision))) { Clock = clock };
        using LexqClient client = server.Connect(
            change: AtEachOpening(() =>
            {
                if (++opening == 1)
                {
                    clock.Leap(Seconds(10));
                }
                else
                {
                    addresses.SetResult([IPAddress.Loopback]);
                }
            }),
            lookUp: _ =>
            {
                lookups++;
                return addresses.Task;
            });
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        // The first attempt opens no connection once the addresses are there.
        Assert.Equal((2, 1, 1), (opening, lookups, server.Connections));
    }

    [Fact]
    public async Task ALookupThatFailsAfterItsCallsIsNoUnobservedError()
    {
        var failure = new SocketException((int)SocketError.TryAgain);
        int unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> count = (_, each) => unobserved += each.Exception.InnerException == failure ? 1 : 0;
        TaskScheduler.UnobservedTaskException += count;
        try
        {
            await LookUpInVainAsync(failure);
            // Leaves the stack of that method, which can still hold the lookup.
            await Task.Yield();
            for (int round = 0; round < 3; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= count;
        }
        Assert.Equal(0, unobserved);

        static async Task LookUpInVainAsync(Exception failure)
        {
            var addresses = new TaskCompletionSource<IPAddress[]>();
            using var client = new LexqClient(FakeLexq.ApiKey, new() { Retries = false }, new LexqClient.Surroundings
            {
                Handler = handler =>
                {
                    Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
                    // As the handler does five seconds after the end of the attempt.
                    handler.ConnectCallback = (context, _) => connect(context, new CancellationToken(canceled: true));
                    return handler;
                },
                LookUp = _ => addresses.Task,
            });
            Assert.Equal("Connection after 1 attempts", Ended(await CallAsync(client)));
            addresses.SetException(failure);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionInUseWhenAnotherIsLostStaysOpen(bool isKept)
    {
        var together = new Meeting(2);
        var arrived = new TaskCompletionSource();
        var answered = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            switch (request.Header("Idempotency-Key"))
            {
                case "together":
                    await together.ArriveAsync();
                    break;
                case "slow":
                    arrived.SetResult();
                    await answered.Task;
                    break;
                case "lost":
                    return false;
                default:
                    break;
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect(new() { Retries = false });
        if (isKept)
        {
            await Task.WhenAll(CallAsync(client, new() { IdempotencyKey = "together" }), CallAsync(client, new() { IdempotencyKey = "together" }));
        }
        Task<ExecuteResult<string>> slow = CallAsync(client, new() { IdempotencyKey = "slow" });
        await arrived.Task;
        Assert.Equal("Connection after 1 attempts", Ended(await CallAsync(client, new() { IdempotencyKey = "lost" })));
        answered.SetResult();
        Assert.Equal(("Decision", "Decision"), (Ended(await slow), Ended(await CallAsync(client))));
        Assert.Equal((isKept ? 5 : 3, 2), (server.Requests.Count, server.Connections));
    }

    [Fact]
    public async Task ACanceledCallLeavesTheOtherConnectionsOpen()
    {
        var both = new Meeting(2);
        using var source = new CancellationTokenSource();
        using var server = new RawServer(async request =>
        {
            await both.ArriveAsync();
            if (request.Header("Idempotency-Key") == "canceled")
            {
                await source.CancelAsync();
                await request.WaitForCloseAsync();
                return false;
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(CallAsync(client), CallAsync(client));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CallAsync(client, new() { IdempotencyKey = "canceled" }, source.Token));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((4, 2), (server.Requests.Count, server.Connections));
    }

    [Fact]
    public async Task NoConnectionOpensForACallThatEnded()
    {
        var ended = new TaskCompletionSource();
        var opened = new TaskCompletionSource<Stream>();
        using var source = new CancellationTokenSource();
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect(change: handler =>
        {
            Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
            handler.ConnectCallback = async (context, cancellationToken) =>
            {
                // As when the threads of the program are all busy, so .NET gets here late.
                await source.CancelAsync();
                await ended.Task;
                Task<Stream> opening = connect(context, cancellationToken).AsTask();
                opened.SetFromTask(await opening.ContinueWith(task => task, TaskScheduler.Default));
                return await opening;
            };
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CallAsync(client, cancellationToken: source.Token));
        ended.SetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => opened.Task);
    }

    [Fact]
    public async Task AnAnswerBeforeTheWholeRequestCounts()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using Socket socket = await listener.AcceptSocketAsync();
            await socket.ReceiveAsync(new byte[1000]);
            await socket.SendAsync(Encoding.ASCII.GetBytes(Http(413, """{"result":"ERROR","errorCode":"C-011","message":"Too large."}""")));
        });
        using var client = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"), Retries = false });
        // More than the buffers of both sockets hold, so the write fails once the server closes its end.
        ExecuteResult<string> result = await client.ExecuteAsync("g", new Dictionary<string, object?> { ["pad"] = new string('x', 20_000_000) }, _ => "fallback");
        await server;
        // What the server left unread resets the connection. By RFC 9112, section 9.6, a system can then
        // drop what it holds of the answer.
        Assert.SkipWhen(OperatingSystem.IsWindows() && Ended(result) == "Connection after 1 attempts", "Windows dropped the answer");
        Assert.Equal("Response 413 C-011 after 1 attempts", Ended(result));
    }

    [Fact]
    public async Task TheRequestsAreNotInTheMetricsOfDotNet()
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        int measured = 0;

        void Count<T>(Instrument instrument, T measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            foreach ((string name, object? value) in tags)
            {
                measured += name == "server.port" && value is int port && port == server.Port ? 1 : 0;
            }
        }

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "System.Net.Http")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>(Count);
        listener.SetMeasurementEventCallback<long>(Count);
        listener.Start();
        using LexqClient client = server.Connect();
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        listener.RecordObservableInstruments();
        Assert.Equal(0, measured);

        // Those of any other client are.
        using var http = new HttpClient();
        using HttpResponseMessage response = await http.GetAsync(new Uri(server.Url));
        listener.RecordObservableInstruments();
        Assert.NotEqual(0, measured);
    }

    [Fact]
    public async Task TheClientKeepsAtMost64UnusedConnections()
    {
        // No call waits for another, however many there are. macOS lets 128 connections wait for a
        // server to accept them, and resets the ones past that.
        const int Calls = 100;
        var together = new Meeting(Calls);
        using var server = new RawServer(async request =>
        {
            await together.ArriveAsync();
            return await request.AnswerAsync(Http(200, ADecision));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(Enumerable.Range(0, Calls).Select(_ => CallAsync(client)));
        Assert.Equal(Calls, server.Connections);
        await server.HasOpenAsync(64);
        together = new Meeting(Calls);
        await Task.WhenAll(Enumerable.Range(0, Calls).Select(_ => CallAsync(client)));
        Assert.Equal(Calls + (Calls - 64), server.Connections);
    }

    [Fact]
    public async Task ConcurrentCallsEachGetTheirOwnAnswer()
    {
        using var server = new RawServer(request =>
        {
            string facts = request.Body["""{"facts":""".Length..^1];
            return request.AnswerAsync(Http(200, $$$"""{"result":"SUCCESS","data":{"traceId":"t","executedAt":"now","totalProcessingTimeMs":1,"inputFacts":{{{facts}}}}}"""));
        });
        using LexqClient client = server.Connect();
        await Task.WhenAll(Enumerable.Range(0, 64).Select(worker => Task.Run(async () =>
        {
            for (int call = 0; call < 20; call++)
            {
                string sent = $"{worker}-{call}";
                ExecuteResult<string> result = await client.ExecuteAsync("g", new Dictionary<string, object?> { ["sent"] = sent }, string (error) => throw error);
                Assert.Equal(sent, result.Decision!.InputFacts["sent"]);
            }
        })));
        Assert.Equal(64 * 20, server.Requests.Count);
        Assert.InRange(server.Connections, 1, 64);
    }

    [Fact]
    public async Task DisposingTheClientClosesItsConnections()
    {
        var both = new Meeting(2);
        var arrived = new TaskCompletionSource();
        var disposed = new TaskCompletionSource();
        using var server = new RawServer(async request =>
        {
            if (request.Header("Idempotency-Key") != "last")
            {
                await both.ArriveAsync();
            }
            else if (arrived.TrySetResult())
            {
                await disposed.Task;
                return await request.AnswerAsync(Http(503, ""));
            }
            return await request.AnswerAsync(Http(200, ADecision));
        });
        // The last call must not run out of time below, because that closes its connection.
        LexqClient client = server.Connect(new() { AttemptTimeout = Seconds(60), Deadline = Seconds(60) });
        await Task.WhenAll(CallAsync(client), CallAsync(client));
        Task<ExecuteResult<string>> last = CallAsync(client, new() { IdempotencyKey = "last" });
        await arrived.Task;
        client.Dispose();
        await server.HasOpenAsync(1);
        disposed.SetResult();
        // The call goes on, and its retry takes a new connection.
        Assert.Equal("Decision", Ended(await last));
        Assert.Equal((4, 3), (server.Requests.Count, server.Connections));
        await server.HasOpenAsync(0);
    }

    [Fact]
    public async Task Https()
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision))) { Certificate = Certificates.Server };
        using LexqClient trusting = server.Connect(change: Certificates.Trust);
        Assert.Equal("Decision", Ended(await CallAsync(trusting)));
        Assert.EndsWith(" HTTP/1.1", Assert.Single(server.Requests).Head.Split("\r\n")[0], StringComparison.Ordinal);

        // A certificate that no known authority issued, and one for another host.
        using LexqClient doubting = server.Connect(new() { Retries = false });
        using var elsewhere = new LexqClient(
            FakeLexq.ApiKey,
            new() { BaseUrl = server.Url.Replace("127.0.0.1", "localhost", StringComparison.Ordinal), Retries = false },
            new LexqClient.Surroundings
            {
                Handler = handler =>
                {
                    Certificates.Trust(handler);
                    return handler;
                },
            });
        foreach (LexqClient client in new[] { doubting, elsewhere })
        {
            LexqException error = (await CallAsync(client)).Error!;
            Assert.Equal((Reason.Connection, "Could not reach LexQ: SecureConnectionError"), (error.Reason, error.Message));
        }
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AConnectionThatCannotOpen()
    {
        var gone = new RawServer(_ => Task.FromResult(false));
        using LexqClient refused = gone.Connect();
        gone.Dispose();
        ExecuteResult<string> result = await CallAsync(refused);
        Assert.Equal("Connection after 2 attempts", Ended(result));
        Assert.Equal("Could not reach LexQ: ConnectionRefused", result.Error!.Message);

        // RFC 6761 keeps the .invalid domain from ever naming a host.
        using var unknown = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = "https://lexq.invalid", Retries = false });
        result = await CallAsync(unknown);
        Assert.Contains(result.Error!.Message, new[] { "Could not reach LexQ: HostNotFound", "Could not reach LexQ: TryAgain" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATlsHandshakeWithoutAnAnswerEndsWithItsAttempt(bool isCanceled)
    {
        var began = new TaskCompletionSource();
        var closed = new TaskCompletionSource<long>();
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)))
        {
            Certificate = Certificates.Server,
            First = async stream =>
            {
                await stream.ReadExactlyAsync(new byte[1]);
                began.SetResult();
                await WaitForCloseAsync(stream);
                closed.SetResult(Stopwatch.GetTimestamp());
            },
        };
        // Long enough for the second handshake on a slow machine.
        using LexqClient client = server.Connect(new() { AttemptTimeout = Seconds(60), Deadline = Seconds(120) }, Certificates.Trust);
        using var source = new CancellationTokenSource();
        Task<ExecuteResult<string>> call = CallAsync(client, cancellationToken: source.Token);
        await began.Task;
        long ended = Stopwatch.GetTimestamp();
        if (isCanceled)
        {
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
        else
        {
            server.Clock.Leap(Seconds(60));
            Assert.Equal("Decision", Ended(await call));
            Assert.Equal(2, server.Connections);
        }
        // The handler by itself would go on for five seconds.
        Assert.InRange(Stopwatch.GetElapsedTime(ended, await closed.Task.WaitAsync(Seconds(30))), TimeSpan.Zero, Seconds(4));
    }

    [Fact]
    public async Task AConnectionThatDoesNotOpenEndsWithItsAttempt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The test relies on what Linux does when a queue is full");
        using var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(0);
        var address = (IPEndPoint)listener.LocalEndPoint!;
        // Fills the queue of connections that wait to be accepted. Linux then drops a request to connect.
        var waiting = new List<Socket>();
        using var full = new CancellationTokenSource(Ms(200));
        while (!full.IsCancellationRequested)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            waiting.Add(socket);
            await socket.ConnectAsync(address, full.Token).AsTask().ContinueWith(_ => { }, TaskScheduler.Default);
        }

        async Task AcceptAsync()
        {
            while (true)
            {
                Socket socket = await listener.AcceptAsync();
                _ = Task.Run(async () =>
                {
                    if (await socket.ReceiveAsync(new byte[4096]) > 0)
                    {
                        await socket.SendAsync(Encoding.ASCII.GetBytes(Http(200, ADecision)));
                    }
                });
            }
        }

        // The first attempt runs out of time while it connects. Only the second can connect.
        var clock = new LeapClock();
        Task<Stream>? first = null;
        using var client = new LexqClient(
            FakeLexq.ApiKey,
            new() { BaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{address.Port}") },
            new LexqClient.Surroundings
            {
                Clock = clock,
                Handler = handler =>
                {
                    Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
                    handler.ConnectCallback = (context, cancellationToken) =>
                    {
                        if (first is null)
                        {
                            first = connect(context, cancellationToken).AsTask();
                            clock.Leap(Seconds(10));
                            return new(first);
                        }
                        waiting.ForEach(socket => socket.Dispose());
                        _ = AcceptAsync();
                        return connect(context, cancellationToken);
                    };
                    return handler;
                },
            });
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        // The handler by itself would go on with the first connection for five seconds.
        await Task.WhenAny(first!, Task.Delay(Seconds(3)));
        Assert.True(first!.IsFaulted);
    }

    /// <summary>A connection whose reader is busy for a while with what each read brings.</summary>
    private sealed class Laborious(Stream connection) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // SslStream too first waits for something to read.
            _ = await connection.ReadAsync(Memory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            int read = await connection.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            for (long began = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(began) < Ms(2);)
            {
                Thread.SpinWait(100);
            }
            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => connection.WriteAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => connection.FlushAsync(cancellationToken);

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                connection.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private const string FloodUrl = "LEXQ_TESTS_FLOOD_URL";

    [Fact(Explicit = true)]
    public async Task CallsToAServerThatNeverStopsSending()
    {
        using var client = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = Environment.GetEnvironmentVariable(FloodUrl)!, Retries = false, Deadline = Seconds(1) }, new LexqClient.Surroundings
        {
            Handler = handler =>
            {
                Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect = handler.ConnectCallback!;
                handler.ConnectCallback = async (context, cancellationToken) => new Laborious(await connect(context, cancellationToken));
                return handler;
            },
        });
        var clock = Stopwatch.StartNew();
        ExecuteResult<string>[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => CallAsync(client)));
        Assert.All(results, result => Assert.Equal("Deadline after 1 attempts", Ended(result)));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, Seconds(10));
    }

    [Fact]
    public async Task AServerThatNeverStopsSendingHoldsNoCallUp()
    {
        byte[] chunks = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1\r\nx\r\n", 10_000)));
        using var server = new RawServer(async request =>
        {
            await request.AnswerAsync("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
            while (true)
            {
                await request.Stream.WriteAsync(chunks);
            }
        });
        // The calls share two threads, and one of the two has to end each call at its deadline.
        await AnotherProcess.RunAsync(typeof(ConnectionTests), nameof(CallsToAServerThatNeverStopsSending), (FloodUrl, server.Url), ("DOTNET_ThreadPool_ForceMaxWorkerThreads", "2"));
    }

    [Fact]
    public async Task ABlockedSynchronizationContextDoesNotHoldACallUp()
    {
        using var server = new RawServer(async request =>
        {
            await Task.Delay(Ms(50));
            return await request.AnswerAsync(Http(400, """{"result":"ERROR","errorCode":"P-015"}"""));
        });
        using LexqClient client = server.Connect();
        bool ended = await Task.Run(() =>
        {
            // Code that waits like this in a desktop app blocks the one thread that runs what is posted.
            SynchronizationContext.SetSynchronizationContext(new NoContext());
            try
            {
                return client.ExecuteAsync("g", s_noFacts, _ => 1).Wait(Seconds(30))
                    && client.ExecuteAsync("g", s_noFacts, async _ => await Task.FromResult(1)).Wait(Seconds(30));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        });
        Assert.True(ended);
    }

    /// <summary>A synchronization context that never runs what is posted to it.</summary>
    private sealed class NoContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
