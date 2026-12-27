using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using static LexQ.Tests.Answers;
using static LexQ.Tests.RawServer;

namespace LexQ.Tests;

public sealed class ProxyTests
{
    private static readonly Dictionary<string, object?> s_noFacts = [];

    private static Task<ExecuteResult<string>> CallAsync(LexqClient client, ExecuteOptions? options = null, CancellationToken cancellationToken = default) =>
        client.ExecuteAsync("g", s_noFacts, _ => "fallback", options, cancellationToken);

    /// <summary>Answers a CONNECT request, and passes on what comes from either side.</summary>
    private static async Task<bool> TunnelAsync(RawRequest request, int port)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, port);
        await request.AnswerAsync("HTTP/1.1 200 OK\r\n\r\n");
        NetworkStream onward = socket.GetStream();
        await Task.WhenAny(request.Stream.CopyToAsync(onward), onward.CopyToAsync(request.Stream));
        return false;
    }

    /// <summary>Returns a client that calls the server through the proxy.</summary>
    private static LexqClient Connect(RawServer server, RawServer proxy) => server.Connect(change: handler =>
    {
        Certificates.Trust(handler);
        handler.Proxy = new WebProxy(proxy.Url);
    });

    [Fact]
    public async Task ItSeesNeitherTheApiKeyNorTheFacts()
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision))) { Certificate = Certificates.Server };
        using var proxy = new RawServer(request => TunnelAsync(request, server.Port));
        using LexqClient client = Connect(server, proxy);
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal("Decision", Ended(await CallAsync(client)));
        Assert.Equal((2, 1), (server.Requests.Count, server.Connections));
        string[] head = Assert.Single(proxy.Requests).Head.Split("\r\n");
        string host = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{server.Port}");
        Assert.Equal([$"CONNECT {host} HTTP/1.1", $"Host: {host}", "User-Agent: lexq-sdk-dotnet/" + ReadmeTests.Version], head);
    }

    [Fact]
    public async Task TheErrorSaysWhenItFailed()
    {
        using var refuses = new RawServer(request => request.AnswerAsync(Http(407, "secret")));
        var gone = new RawServer(_ => Task.FromResult(false));
        (string Url, string Problem)[] proxies =
        [
            (refuses.Url, "the proxy answered 407"),
            (gone.Url, "the connection to the proxy failed: ConnectionRefused"),
        ];
        gone.Dispose();
        foreach ((string url, string problem) in proxies)
        {
            using var client = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = "https://lexq.invalid", Retries = false }, new LexqClient.Surroundings
            {
                Handler = handler =>
                {
                    handler.Proxy = new WebProxy(url);
                    return handler;
                },
            });
            LexqException error = (await CallAsync(client)).Error!;
            Assert.Equal((Reason.Connection, "Could not reach LexQ: " + problem), (error.Reason, error.Message));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AConnectionThatItDoesNotOpenEndsWithItsAttempt(bool answersConnect, bool isCanceled)
    {
        var waiting = new TaskCompletionSource();
        var closed = new TaskCompletionSource();
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision))) { Certificate = Certificates.Server };
        using var proxy = new RawServer(async request =>
        {
            if (request.Connection > 1)
            {
                return await TunnelAsync(request, server.Port);
            }
            if (answersConnect)
            {
                await request.AnswerAsync("HTTP/1.1 200 OK\r\n\r\n");
                // The first byte of the TLS handshake, which gets no answer.
                await request.Stream.ReadExactlyAsync(new byte[1]);
            }
            waiting.SetResult();
            await request.WaitForCloseAsync();
            closed.SetResult();
            return false;
        });
        using LexqClient client = Connect(server, proxy);
        using var source = new CancellationTokenSource();
        Task<ExecuteResult<string>> call = CallAsync(client, cancellationToken: source.Token);
        await waiting.Task;
        var clock = Stopwatch.StartNew();
        if (isCanceled)
        {
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }
        else
        {
            server.Clock.Leap(Seconds(10));
            Assert.Equal("Decision", Ended(await call));
        }
        await closed.Task.WaitAsync(Seconds(30));
        // The handler by itself would go on for five seconds.
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, Seconds(4));
    }

    private const string LocalUrl = "LEXQ_TESTS_LOCAL_URL";

    [Fact(Explicit = true)]
    public async Task CallsOfAnotherProcess()
    {
        string local = Environment.GetEnvironmentVariable(LocalUrl)!;
        foreach (string baseUrl in new[] { "https://lexq.invalid", local, local.Replace("127.0.0.1", "LOCALHOST", StringComparison.Ordinal) })
        {
            using var client = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = baseUrl, Retries = false });
            await CallAsync(client);
        }
    }

    [Fact]
    public async Task TheOneThatTheEnvironmentNamesIsUsedForHttpsAlone()
    {
        using var proxy = new RawServer(request => request.AnswerAsync(Http(502, "")));
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        string[] names = ["HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY"];
        // .NET reads the names of the proxies once per process.
        await AnotherProcess.RunAsync(
            typeof(ProxyTests),
            nameof(CallsOfAnotherProcess),
            [
                .. names.SelectMany(name => new[] { name, name.ToLowerInvariant() }).Select(name => (name, (string?)null)),
                ("HTTPS_PROXY", proxy.Url),
                ("HTTP_PROXY", proxy.Url),
                (LocalUrl, server.Url),
            ]);
        Assert.Equal("CONNECT lexq.invalid:443 HTTP/1.1", Assert.Single(proxy.Requests).Head.Split("\r\n")[0]);
        // A proxy would see the API key of a request over plain http.
        Assert.Equal(["/api/v1/execution/groups/g", "/api/v1/execution/groups/g"], server.Requests.Select(request => request.Path));
    }
}
