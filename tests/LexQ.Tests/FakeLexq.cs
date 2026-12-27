using System.Globalization;
using System.Net;
using System.Text;

namespace LexQ.Tests;

// No test calls LexQ. Those that measure time call a stand-in for its HTTP side, FakeLexq, on a
// VirtualClock. Those that look at connections and bytes call a RawServer on this machine, on a
// LeapClock.

/// <summary>Answers one request, which ends as canceled when the attempt does.</summary>
internal delegate Task<HttpResponseMessage> Responder(VirtualClock clock, CancellationToken attempt);

/// <summary>A request that FakeLexq got.</summary>
internal sealed record Received(string Key, string Body, TimeSpan At);

/// <summary>
/// Stands in for LexQ and for the network in front of it. It answers the first request with its first
/// responder, the second with its second, and every later one with its last.
/// </summary>
internal sealed class FakeLexq : HttpMessageHandler
{
    internal const string ApiKey = "test-key-1";

    private readonly int _thread = Environment.CurrentManagedThreadId;

    internal FakeLexq(params Responder[] responders)
        : this(null, responders)
    {
    }

    internal FakeLexq(LexqClientOptions? options, params Responder[] responders)
    {
        // The test runner has a synchronization context, in which the code of a test would go on later.
        SynchronizationContext.SetSynchronizationContext(null);
        Responders = responders;
        Client = new LexqClient(ApiKey, options, new LexqClient.Surroundings
        {
            Clock = Clock,
            Handler = handler =>
            {
                Handlers.Add(handler);
                return this;
            },
        });
    }

    /// <summary>The handlers that this object took the place of, one for each connection.</summary>
    internal List<SocketsHttpHandler> Handlers { get; } = [];

    internal VirtualClock Clock { get; } = new();

    /// <summary>A client whose attempts this object answers.</summary>
    internal LexqClient Client { get; }

    internal Responder[] Responders { get; set; }

    internal List<Received> Requests { get; } = [];

    /// <summary>Starts a call whose fallback returns "fallback".</summary>
    internal Task<ExecuteResult<string>> Start(ExecuteOptions? options = null, Dictionary<string, object?>? facts = null, CancellationToken cancellationToken = default) =>
        Client.ExecuteAsync("g", facts ?? [], _ => "fallback", options, cancellationToken);

    /// <summary>Makes such a call and lets time pass until it ends.</summary>
    internal ExecuteResult<string> Execute(ExecuteOptions? options = null, Dictionary<string, object?>? facts = null, CancellationToken cancellationToken = default) =>
        Clock.Run(Start(options, facts, cancellationToken));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Were the client to go on elsewhere, time could pass while it still works.
        Assert.Equal(_thread, Environment.CurrentManagedThreadId);
        Requests.Add(new Received(
            request.Headers.GetValues("Idempotency-Key").Single(),
            await request.Content!.ReadAsStringAsync(cancellationToken),
            Clock.Now));
        return await Responders[Math.Min(Requests.Count, Responders.Length) - 1](Clock, cancellationToken);
    }
}

/// <summary>What a FakeLexq can answer, and how a call ended.</summary>
internal static class Answers
{
    internal const string ADecision = """{"result":"SUCCESS","data":{"traceId":"trace-1","executedAt":"2026-12-01T00:00:00Z","totalProcessingTimeMs":3}}""";

    /// <summary>Answers with a decision.</summary>
    internal static readonly Responder Decides = Raw(200, ADecision);

    /// <summary>Never answers.</summary>
    internal static readonly Responder Hangs = (_, attempt) =>
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        attempt.Register(() => never.SetCanceled(attempt));
        return never.Task;
    };

    /// <summary>Closes the connection without an answer.</summary>
    internal static readonly Responder Drops = (_, _) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ResponseEnded, "secret"));

    /// <summary>Answers with an error of LexQ.</summary>
    internal static Responder Fails(int status, string code = "", string? retryAfter = null) =>
        Raw(status, $$"""{"result":"ERROR","errorCode":"{{code}}","message":"Something went wrong."}""", retryAfter);

    internal static Responder Raw(int status, string body, string? retryAfter = null) => (_, _) =>
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        if (retryAfter is not null)
        {
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        }
        return Task.FromResult(response);
    };

    /// <summary>Waits, then answers as another responder does.</summary>
    internal static Responder After(TimeSpan wait, Responder respond) => async (clock, attempt) =>
    {
        await Task.Delay(wait, clock, attempt);
        return await respond(clock, attempt);
    };

    /// <summary>
    /// Describes how a call ended: with a decision, or with the reason, the status, and the code of its
    /// error after its attempts.
    /// </summary>
    internal static string Ended<T>(ExecuteResult<T> result)
    {
        if (result.Error is not { } error)
        {
            return "Decision";
        }
        string[] parts = [error.Reason.ToString(), error.Status?.ToString(CultureInfo.InvariantCulture) ?? "", error.ErrorCode ?? "", $"after {error.Attempts.Count} attempts"];
        return string.Join(' ', parts.Where(part => part.Length > 0));
    }

    internal static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    internal static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);
}
