using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using static LexQ.Tests.Answers;
using static LexQ.Tests.RawServer;

namespace LexQ.Tests;

public sealed class RequestTests
{
    private static readonly Dictionary<string, object?> s_noFacts = [];

    [Fact]
    public async Task TheBytesOfARequest()
    {
        // The caller's service traces its own work. The request tells LexQ nothing of it, and gets no
        // span of its own.
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("test");
        using Activity activity = source.StartActivity("order")!;
        activity.TraceStateString = "a=b";
        activity.AddBaggage("c", "d");

        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect();
        await client.ExecuteAsync("group-1", new Dictionary<string, object?> { ["amount"] = 1 }, int (error) => throw error, new() { IdempotencyKey = "key-1" });

        RawRequest request = Assert.Single(server.Requests);
        string[] head = request.Head.Split("\r\n");
        Assert.Equal("POST /api/v1/execution/groups/group-1 HTTP/1.1", head[0]);
        string[] headers =
        [
            "Accept: application/json",
            "Content-Length: 22",
            "Content-Type: application/json",
            string.Create(CultureInfo.InvariantCulture, $"Host: 127.0.0.1:{server.Port}"),
            "Idempotency-Key: key-1",
            "User-Agent: lexq-sdk-dotnet/" + ReadmeTests.Version,
            "x-api-key: " + FakeLexq.ApiKey,
        ];
        Assert.Equal(headers, head.Skip(1).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal("""{"facts":{"amount":1}}""", request.Body);
        // The listener hears the spans of other tests too. Those are not part of this trace.
        Assert.Equal(["order"], spans.Where(span => span.TraceId == activity.TraceId).Select(span => span.OperationName));
    }

    [Fact]
    public void TheContextsGoOutWhenTheCallHasThem()
    {
        var lexq = new FakeLexq(Decides);
        lexq.Execute();
        lexq.Execute(new() { Contexts = new Dictionary<string, object?>() });
        lexq.Execute(new() { Contexts = new Dictionary<string, object?> { ["trafficKey"] = "k" } });
        Assert.Equal(
            ["""{"facts":{}}""", """{"facts":{},"contexts":{}}""", """{"facts":{},"contexts":{"trafficKey":"k"}}"""],
            lexq.Requests.Select(request => request.Body));
    }

    [Theory]
    [InlineData("", "a b/c?d#e%f+g~\u20ac;h,i", "/api/v1/execution/groups/a%20b%2Fc%3Fd%23e%25f%2Bg~%E2%82%AC%3Bh%2Ci")]
    [InlineData("", "...", "/api/v1/execution/groups/...")]
    [InlineData("", "%2F", "/api/v1/execution/groups/%252F")]
    [InlineData("", "\ud83d\ude00", "/api/v1/execution/groups/%F0%9F%98%80")]
    // Uri by itself drops this space in .NET 11.
    [InlineData("", "\u00e9 ", "/api/v1/execution/groups/%C3%A9%20")]
    [InlineData("/", "g", "/api/v1/execution/groups/g")]
    [InlineData("/a%2Fb/c//", "g", "/a%2Fb/c/api/v1/execution/groups/g")]
    public async Task ThePath(string basePath, string groupId, string path)
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using var client = new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = server.Url + basePath });
        await client.ExecuteAsync(groupId, s_noFacts, int (error) => throw error);
        Assert.Equal(path, Assert.Single(server.Requests).Path);
    }

    [Fact]
    public async Task AKeyArrivesUnchanged()
    {
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect();
        string[] keys = ["a", "a  b~!", "\"k\",(1)", new string('k', 300)];
        foreach (string key in keys)
        {
            await client.ExecuteAsync("g", s_noFacts, int (error) => throw error, new() { IdempotencyKey = key });
        }
        Assert.Equal(keys, server.Requests.Select(request => request.Header("Idempotency-Key")));
    }

    [Theory]
    [InlineData("", "The idempotency key is empty")]
    [InlineData(" ", null)]
    [InlineData(" a", null)]
    [InlineData("a ", null)]
    [InlineData("a\nb", null)]
    [InlineData("\u00e9", null)]
    [InlineData("a\u007f", null)]
    public void AKeyThatAHeaderWouldChangeIsRefused(string key, string? problem)
    {
        problem ??= "The idempotency key must be printable ASCII with no space at either end, so a header carries it unchanged. Hash an ID that is not ASCII first";
        var lexq = new FakeLexq(Decides);
        LexqException error = lexq.Execute(new() { IdempotencyKey = key }).Error!;
        Assert.Equal((Reason.InvalidInput, problem, null), (error.Reason, error.Message, error.IdempotencyKey));
        Assert.Equal(problem, Assert.IsType<ArgumentException>(error.InnerException).Message);
        Assert.Empty(error.Attempts);
        Assert.Empty(lexq.Requests);
    }

    [Fact]
    public void ARefusedValueNamesItsKeyPathAndNotItself()
    {
        var lexq = new FakeLexq(Decides);
        LexqException error = lexq.Execute(new() { IdempotencyKey = "key-1" }, new() { ["items"] = new object[] { "secret", "secret"u8.ToArray() } }).Error!;
        const string Problem = "facts.items[1] has type System.Byte[], which the client does not send";
        Assert.Equal((Reason.InvalidInput, Problem, "key-1"), (error.Reason, error.Message, error.IdempotencyKey));
        Assert.Equal(Problem, Assert.IsType<ArgumentException>(error.InnerException).Message);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(lexq.Requests);
    }

    private sealed class ThrowingList(Exception error) : System.Collections.ArrayList
    {
        public override System.Collections.IEnumerator GetEnumerator() => throw error;
    }

    [Fact]
    public void WhatTheCallersOwnObjectsThrowEndsTheCallWithoutItsMessage()
    {
        var lexq = new FakeLexq(Decides);
        LexqException error = lexq.Execute(facts: new() { ["a"] = new ThrowingList(new FormatException("secret")) }).Error!;
        Assert.Equal((Reason.InvalidInput, "The facts or contexts threw System.FormatException while the client read them"), (error.Reason, error.Message));
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(lexq.Requests);
    }

    [Theory]
    [InlineData("https://api.lexq.io/api/v1/execution/groups/g", null)]
    [InlineData("https://api.lexq.io:8443/prefix/api/v1/execution/groups/g", "HTTPS://API.LEXQ.IO:8443/prefix/")]
    [InlineData("https://[2001:db8::1]:8443/api/v1/execution/groups/g", "https://[2001:db8::1]:8443")]
    [InlineData("http://localhost/api/v1/execution/groups/g", "http://localhost:")]
    public void WhereCallsGo(string url, string? baseUrl)
    {
        var options = new LexqClientOptions();
        Assert.Equal(url, new Target(baseUrl ?? options.BaseUrl, "options").ForGroup("g").ToString());
    }

    private const string Absolute = "must be an absolute URL, such as https://api.lexq.io";
    private const string Https = "must use https. Plain http is accepted only for localhost, 127.0.0.1, and [::1]";
    private const string Query = "must not have a query or a fragment";
    private const string Port = "must have a port from 1 to 65535";
    private const string Credentials = "must not carry credentials. Pass the API key to LexqClient";

    [Theory]
    [InlineData("https://api.lexq.io", null)]
    [InlineData("HTTPS://API.LEXQ.IO:8443/prefix", null)]
    [InlineData("https://192.0.2.1", null)]
    [InlineData("https://[2001:db8::1]:8443", null)]
    [InlineData("http://localhost", null)]
    [InlineData("http://localhost:", null)]
    [InlineData("http://LOCALHOST:8080", null)]
    [InlineData("http://127.0.0.1:1", null)]
    [InlineData("http://[::1]:8080/", null)]
    [InlineData("http://api.lexq.io", Https)]
    [InlineData("http://127.0.0.2", Https)]
    [InlineData("http://localhost.example.com", Https)]
    [InlineData("ftp://api.lexq.io", Https)]
    [InlineData("api.lexq.io", Absolute)]
    [InlineData("//api.lexq.io", Absolute)]
    [InlineData("/api", Absolute)]
    [InlineData("https:api.lexq.io", Absolute)]
    [InlineData("https://", Absolute)]
    [InlineData("https://:443", Absolute)]
    [InlineData("file:///etc/hosts", Absolute)]
    [InlineData("", Absolute)]
    [InlineData(null, Absolute)]
    [InlineData(" https://api.lexq.io", Absolute)]
    [InlineData("https://api.lexq.io/a b", Absolute)]
    [InlineData("https://api.lexq.io/\u20ac", Absolute)]
    [InlineData("https://[::1", Absolute)]
    [InlineData("https://api.lexq.io:port", Absolute)]
    [InlineData("https://api.lexq.io:0", Port)]
    [InlineData("https://api.lexq.io:65536", Port)]
    [InlineData("https://api.lexq.io:99999999999/", Port)]
    [InlineData("https://api.lexq.io/?q=1", Query)]
    [InlineData("https://api.lexq.io?", Query)]
    [InlineData("https://api.lexq.io/#top", Query)]
    [InlineData("https://user:secret@api.lexq.io", Credentials)]
    [InlineData("https://secret@api.lexq.io", Credentials)]
    public void TheBaseUrl(string? baseUrl, string? problem)
    {
        ArgumentException? error = Record.Exception(() => new LexqClient(FakeLexq.ApiKey, new() { BaseUrl = baseUrl! }).Dispose()) as ArgumentException;
        Assert.Equal(problem is null ? null : $"BaseUrl {problem} (Parameter 'options')", error?.Message);
    }

    [Fact]
    public void OptionsOutOfRange()
    {
        foreach (TimeSpan time in new[] { TimeSpan.Zero, Seconds(-1), Timeout.InfiniteTimeSpan, TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) })
        {
            foreach ((LexqClientOptions options, string name) in new[]
            {
                (new LexqClientOptions { Deadline = time }, "Deadline"),
                (new LexqClientOptions { AttemptTimeout = time }, "AttemptTimeout"),
                (new LexqClientOptions { BreakerCooldown = time }, "BreakerCooldown"),
            })
            {
                var error = Assert.Throws<ArgumentOutOfRangeException>(() => new LexqClient(FakeLexq.ApiKey, options));
                Assert.Equal($"{name} must be more than 0 and at most 1 day (Parameter 'options')", error.Message);
            }
        }
        Assert.Equal(
            "BreakerThreshold must be at least 1 (Parameter 'options')",
            Assert.Throws<ArgumentOutOfRangeException>(() => new LexqClient(FakeLexq.ApiKey, new() { BreakerThreshold = 0 })).Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a secret")]
    [InlineData(" secret")]
    [InlineData("secret\n")]
    [InlineData("s\u20accret")]
    [InlineData("secret\0")]
    [InlineData("secret\u007f")]
    public void AnApiKeyOfAnotherForm(string apiKey)
    {
        var error = Assert.Throws<ArgumentException>(() => new LexqClient(apiKey));
        Assert.Equal("The API key must be a LexQ API key: printable ASCII with no spaces (Parameter 'apiKey')", error.Message);
    }

    [Fact]
    public void AMissingApiKey() => Assert.Equal("apiKey", Assert.Throws<ArgumentNullException>(() => new LexqClient(null!)).ParamName);

    [Theory]
    [InlineData("Browser", "in a web page, the API key would reach every user of the page")]
    [InlineData("Android", "on Android, the API key would reach every user of the app")]
    [InlineData("iOS", "on iOS, the API key would reach every user of the app")]
    [InlineData("tvOS", "on tvOS, the API key would reach every user of the app")]
    [InlineData("MacCatalyst", "on Mac Catalyst, the API key would reach every user of the app")]
    [InlineData("watchOS", "on watchOS, the API key would reach every user of the app")]
    public void ItDoesNotStartWhereTheKeyWouldReachUsers(string platform, string where)
    {
        // Mac Catalyst answers to the name of iOS too.
        bool IsPlatform(string name) => name == platform || (platform == "MacCatalyst" && name == "iOS");
        var error = Assert.Throws<PlatformNotSupportedException>(() => new LexqClient(FakeLexq.ApiKey, null, new LexqClient.Surroundings { IsPlatform = IsPlatform }));
        Assert.Equal($"LexqClient runs on a server only: {where}", error.Message);
        // The compiler warns about the same platforms.
        Assert.Contains(
            typeof(LexqClient).GetConstructors().Single().GetCustomAttributes(inherit: false).OfType<UnsupportedOSPlatformAttribute>(),
            attribute => attribute.PlatformName.Equals(platform, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Observer<T>(Action<T> see) : IObserver<T>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(T value) => see(value);
    }

    /// <summary>Listens to every event of .NET's HTTP client, with those meant for finding faults in it.</summary>
    private sealed class HttpEvents(ConcurrentQueue<string> seen) : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name is "System.Net.Http" or "Private.InternalDiagnostics.System.Net.Http")
            {
                EnableEvents(eventSource, EventLevel.LogAlways, EventKeywords.All);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => seen.Enqueue(string.Join(' ', eventData.Payload!));
    }

    [Fact]
    public async Task AListenerInTheCallersProgramDoesNotSeeTheApiKey()
    {
        // Tracing libraries subscribe to these events, and one that .NET writes for a request can hold
        // its headers.
        var seen = new ConcurrentQueue<string>();
        using var events = new HttpEvents(seen);
        using IDisposable subscription = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(source =>
            source.Subscribe(new Observer<KeyValuePair<string, object?>>(written => seen.Enqueue($"{written.Key}: {written.Value}")))));
        using var server = new RawServer(request => request.AnswerAsync(Http(200, ADecision)));
        using LexqClient client = server.Connect();
        await client.ExecuteAsync("g", s_noFacts, int (error) => throw error);
        Assert.Contains(seen, written => written.Contains($"POST {server.Url}/api/v1/execution/groups/g", StringComparison.Ordinal));
        Assert.DoesNotContain(seen, written => written.Contains(FakeLexq.ApiKey, StringComparison.Ordinal));
    }

    [Fact]
    public void NothingShowsTheApiKey()
    {
        var lexq = new FakeLexq(new LexqClientOptions { Retries = false }, Fails(401, "A-003"), Fails(503), Drops);
        Assert.Equal("LexQ.LexqClient", lexq.Client.ToString());
        Assert.Equal("{}", JsonSerializer.Serialize(lexq.Client));
        for (int call = 0; call < 3; call++)
        {
            Assert.DoesNotContain(FakeLexq.ApiKey, lexq.Execute().Error!.ToString(), StringComparison.Ordinal);
        }
    }
}
