using System.Globalization;
using System.Net;
using System.Runtime.Versioning;

namespace LexQ;

/// <summary>
/// Calls the LexQ execution API. A service creates one client and shares it: a client is safe to use
/// from many threads at once, and its calls share one circuit breaker and the connections it keeps
/// open.
/// </summary>
public sealed class LexqClient : IDisposable
{
    private static readonly TimeSpan s_longestTime = TimeSpan.FromDays(1);

    // The systems on which the API key would reach every user, by the names OperatingSystem gives them.
    private static readonly (string Name, string Where)[] s_refusedPlatforms =
    [
        ("Browser", "in a web page, the API key would reach every user of the page"),
        ("Android", "on Android, the API key would reach every user of the app"),
        // Mac Catalyst counts as iOS too, so it comes first.
        ("MacCatalyst", "on Mac Catalyst, the API key would reach every user of the app"),
        ("iOS", "on iOS, the API key would reach every user of the app"),
        ("tvOS", "on tvOS, the API key would reach every user of the app"),
        ("watchOS", "on watchOS, the API key would reach every user of the app"),
    ];

    private readonly TimeProvider _clock;
    private readonly Random _random;
    private readonly Target _target;
    private readonly Sender _sender;
    // Null when the breaker is off.
    private readonly Breaker? _breaker;
    private readonly TimeSpan _attemptTimeout;
    private readonly TimeSpan _deadline;
    private readonly bool _retries;

    /// <summary>Creates a client that sends the API key with every call.</summary>
    /// <param name="apiKey">A LexQ API key. Keep it on the server.</param>
    /// <param name="options">The options of the client, or null for the defaults.</param>
    /// <exception cref="ArgumentException">
    /// The API key is not printable ASCII without spaces, or an option is out of range.
    /// </exception>
    /// <exception cref="PlatformNotSupportedException">
    /// The program runs in a web page or a mobile app, where the API key would reach every user. Keep
    /// the client out of a desktop app for the same reason. It starts there, because it cannot tell
    /// such an app from a server.
    /// </exception>
    [UnsupportedOSPlatform("browser")]
    [UnsupportedOSPlatform("android")]
    [UnsupportedOSPlatform("ios")]
    [UnsupportedOSPlatform("tvos")]
    [UnsupportedOSPlatform("maccatalyst")]
    [UnsupportedOSPlatform("watchos")]
    public LexqClient(string apiKey, LexqClientOptions? options = null)
        : this(apiKey, options, new Surroundings())
    {
    }

    internal LexqClient(string apiKey, LexqClientOptions? options, Surroundings surroundings)
    {
        foreach ((string name, string where) in s_refusedPlatforms)
        {
            if (surroundings.IsPlatform(name))
            {
                throw new PlatformNotSupportedException($"{nameof(LexqClient)} runs on a server only: {where}");
            }
        }
        ArgumentNullException.ThrowIfNull(apiKey);
        if (apiKey.Length == 0 || apiKey.AsSpan().ContainsAnyExceptInRange('!', '~'))
        {
            throw new ArgumentException("The API key must be a LexQ API key: printable ASCII with no spaces", nameof(apiKey));
        }
        options ??= new LexqClientOptions();
        _clock = surroundings.Clock;
        _random = surroundings.Random;
        _target = new Target(options.BaseUrl, nameof(options));
        _deadline = Time(options.Deadline, nameof(LexqClientOptions.Deadline), nameof(options));
        _attemptTimeout = Time(options.AttemptTimeout, nameof(LexqClientOptions.AttemptTimeout), nameof(options));
        _retries = options.Retries;
        TimeSpan cooldown = Time(options.BreakerCooldown, nameof(LexqClientOptions.BreakerCooldown), nameof(options));
        if (options.BreakerThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"{nameof(LexqClientOptions.BreakerThreshold)} must be at least 1");
        }
        _breaker = options.Breaker ? new Breaker(options.BreakerThreshold, cooldown, _clock) : null;
        // A proxy that the system names is for other machines than this one.
        _sender = new Sender(apiKey, usesProxy: !_target.IsPlainHttp, surroundings);
    }

    /// <summary>What a client takes from the program around it, which the tests replace.</summary>
    internal sealed class Surroundings
    {
        internal TimeProvider Clock { get; init; } = TimeProvider.System;

        internal Random Random { get; init; } = Random.Shared;

        internal Func<string, bool> IsPlatform { get; init; } = OperatingSystem.IsOSPlatform;

        /// <summary>Changes the handler of each connection, or puts another in its place.</summary>
        internal Func<SocketsHttpHandler, HttpMessageHandler> Handler { get; init; } = handler => handler;

        /// <summary>Returns the addresses of a host.</summary>
        internal Func<string, Task<IPAddress[]>> LookUp { get; init; } = Dns.GetHostAddressesAsync;
    }

    /// <summary>
    /// Sends the facts to a policy group and returns LexQ's decision, or the value that the fallback
    /// returns when the call fails.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fallback receives the <see cref="LexqException"/> that says why the call failed, and returns
    /// the caller's own value. It runs for every failure and outside the deadline, on a thread-pool
    /// thread or, when the call ends without waiting for anything, on the thread that made the call.
    /// When it throws, awaiting the returned task throws that exception.
    /// </para>
    /// <para>
    /// Every attempt of a call sends the same <c>Idempotency-Key</c> and the same bytes. LexQ may still
    /// finish and bill a decision whose request went out before the call was canceled or ran out of
    /// time. If that decision succeeded, repeating the call with the same key within 24 hours returns
    /// it, unless a fault on LexQ's side keeps LexQ from finding it. A canceled call does not report its
    /// key, so pass your own with <see cref="ExecuteOptions.IdempotencyKey"/> when you may cancel a call
    /// but still want its decision.
    /// </para>
    /// <para>
    /// The facts and the contexts are read before this method returns. They can hold strings, bools,
    /// integers, <see cref="decimal"/>, <see cref="double"/>, <see cref="float"/>,
    /// <see cref="LexqDecimal"/>, and <see cref="System.Text.Json.JsonElement"/> values, null,
    /// dictionaries with string keys, lists, and arrays of one dimension, except those of bytes. Any
    /// other value, such as a set, a <c>byte[]</c>, a <see cref="DateTime"/>, or an object of your own
    /// class, ends the call with the fallback.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of the fallback's value.</typeparam>
    /// <param name="groupId">The ID of the policy group.</param>
    /// <param name="facts">The facts that LexQ evaluates.</param>
    /// <param name="fallback">Returns the value to use when the call fails.</param>
    /// <param name="options">The options of the call, or null for those of the client.</param>
    /// <param name="cancellationToken">
    /// Cancels the call. The client then stops the attempt in flight, and the task ends as canceled,
    /// without the fallback.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The group ID, the facts, or the fallback is null, or the group ID or the deadline is out of range.
    /// This and the <see cref="ObjectDisposedException"/> are thrown at once, not by the task.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    /// <exception cref="OperationCanceledException">The call was canceled.</exception>
    public Task<ExecuteResult<T>> ExecuteAsync<T>(
        string groupId,
        IReadOnlyDictionary<string, object?> facts,
        Func<LexqException, T> fallback,
        ExecuteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        long began = _clock.GetTimestamp();
        ArgumentNullException.ThrowIfNull(fallback);
        return EndAsync(Begin(began, groupId, facts, options, cancellationToken), fallback);

        static async Task<ExecuteResult<T>> EndAsync(Task<Ending> call, Func<LexqException, T> fallback)
        {
            Ending ending = await call.ConfigureAwait(false);
            return ending.Decision is { } decision
                ? new(decision)
                : new(await FinishAsync(fallback(ending.Error!)).ConfigureAwait(false), ending.Error!);
        }
    }

    /// <inheritdoc cref="ExecuteAsync{T}(string, IReadOnlyDictionary{string, object?}, Func{LexqException, T}, ExecuteOptions?, CancellationToken)"/>
    public Task<ExecuteResult<T>> ExecuteAsync<T>(
        string groupId,
        IReadOnlyDictionary<string, object?> facts,
        Func<LexqException, Task<T>> fallback,
        ExecuteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        long began = _clock.GetTimestamp();
        ArgumentNullException.ThrowIfNull(fallback);
        return EndAsync(Begin(began, groupId, facts, options, cancellationToken), fallback);

        static async Task<ExecuteResult<T>> EndAsync(Task<Ending> call, Func<LexqException, Task<T>> fallback)
        {
            Ending ending = await call.ConfigureAwait(false);
            if (ending.Decision is { } decision)
            {
                return new(decision);
            }
            Task<T> value = fallback(ending.Error!) ?? throw new InvalidOperationException("The fallback returned null instead of a task");
            return new(await FinishAsync(await value.ConfigureAwait(false)).ConfigureAwait(false), ending.Error!);
        }
    }

    /// <summary>Returns the value of a fallback, once it has ended if it is a task.</summary>
    private static async Task<T> FinishAsync<T>(T value)
    {
        // An async lambda that only throws and declares no return type has no value, so the compiler
        // takes its task for the value. A caller has no reason to wait for that task. The client does,
        // and the exception in the task ends the call.
        if (value is Task task)
        {
            await task.ConfigureAwait(false);
        }
        return value;
    }

    /// <summary>
    /// Closes the connections that the client keeps open. Calls that are still running go on to their
    /// end, and a new one throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    public void Dispose() => _sender.Dispose();

    /// <summary>How a call ended: with LexQ's decision or with the error for the fallback.</summary>
    private readonly record struct Ending(Decision? Decision, LexqException? Error);

    /// <summary>A call whose arguments are in range.</summary>
    /// <param name="Target">Where its requests go.</param>
    /// <param name="Began">When it began.</param>
    /// <param name="Deadline">How long it can take from then.</param>
    /// <param name="Retries">Whether it tries again.</param>
    /// <param name="IdempotencyKey">The key that each of its attempts sends.</param>
    /// <param name="Body">The bytes that each of its attempts sends.</param>
    private sealed record Call(Uri Target, long Began, TimeSpan Deadline, bool Retries, string IdempotencyKey, ReadOnlyMemory<byte> Body);

    // Checks the arguments, throws at once when one is wrong, and starts the call.
    private Task<Ending> Begin(long began, string groupId, IReadOnlyDictionary<string, object?> facts, ExecuteOptions? options, CancellationToken cancellationToken)
    {
        Uri target = _target.ForGroup(groupId);
        ArgumentNullException.ThrowIfNull(facts);
        TimeSpan deadline = options?.Deadline is { } given ? Time(given, nameof(ExecuteOptions.Deadline), nameof(options)) : _deadline;
        _sender.ThrowIfDisposed();
        return RunAsync(target, began, deadline, facts, options, cancellationToken);
    }

    private async Task<Ending> RunAsync(Uri target, long began, TimeSpan deadline, IReadOnlyDictionary<string, object?> facts, ExecuteOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? key = options?.IdempotencyKey;
        if (key is not null && KeyProblem(key) is { } refused)
        {
            // The error leaves the key out: such a key can hold a line break.
            return Refused(refused, null);
        }
        key ??= Guid.NewGuid().ToString();
        if (WriteBody(facts, options?.Contexts, out ReadOnlyMemory<byte> body) is { } problem)
        {
            return Refused(problem, key);
        }
        var call = new Call(target, began, deadline, options?.Retries ?? _retries, key, body);
        if (_breaker is null)
        {
            return await AttemptsAsync(call, cancellationToken).ConfigureAwait(false);
        }
        if (_breaker.Enter() is not { } ticket)
        {
            return new Ending(null, new LexqException(new Failure(Reason.BreakerOpen, "The circuit breaker is open, so the call did not reach LexQ"), [], key));
        }
        BreakerNote note = BreakerNote.Nothing;
        try
        {
            Ending ending = await AttemptsAsync(call, cancellationToken).ConfigureAwait(false);
            note = NoteOf(ending);
            return ending;
        }
        finally
        {
            _breaker.Leave(ticket, note);
        }
    }

    private static Ending Refused(string problem, string? key) =>
        new(null, new LexqException(new Failure(Reason.InvalidInput, problem), [], key));

    // Writes the request body. Returns null, or why the client does not send it.
    private static string? WriteBody(IReadOnlyDictionary<string, object?> facts, IReadOnlyDictionary<string, object?>? contexts, out ReadOnlyMemory<byte> body)
    {
        body = default;
        try
        {
            body = BodyWriter.Write(facts, contexts);
            return null;
        }
        catch (RefusedException refused)
        {
            return refused.Message;
        }
        catch (Exception error)
        {
            // Thrown by the caller's own objects while the client read them, such as a dictionary that
            // another thread changed. Its message can hold a value from the facts, so the error gives
            // its type alone.
            return $"The facts or contexts threw {BodyWriter.NameOf(error.GetType()) ?? "an exception"} while the client read them";
        }
    }

    // Returns what is wrong with an idempotency key that a header would not carry unchanged.
    private static string? KeyProblem(string key) => key switch
    {
        "" => "The idempotency key is empty",
        [' ', ..] or [.., ' '] => NotCarried,
        _ => LogText.IsPrintableAscii(key) ? null : NotCarried,
    };

    private const string NotCarried = "The idempotency key must be printable ASCII with no space at either end, so a header carries it unchanged. Hash an ID that is not ASCII first";

    // A P-003 does not count: LexQ answered, and an action of one rule failed.
    private static BreakerNote NoteOf(Ending ending) => ending.Error switch
    {
        null => BreakerNote.Answered,
        { Attempts.Count: 0 } => BreakerNote.Nothing,
        { Reason: not Reason.Response } or { Status: >= 500 and < 600, ErrorCode: not Retry.ActionFailed } => BreakerNote.Failed,
        _ => BreakerNote.Answered,
    };

    // Sends the request until it gets a decision, gets an answer that is not worth another attempt, or
    // runs out of time or attempts.
    private async Task<Ending> AttemptsAsync(Call call, CancellationToken cancellationToken)
    {
        var made = new List<Attempt>();
        bool resent = false, fresh = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long started = _clock.GetTimestamp();
            TimeSpan left = call.Deadline - _clock.GetElapsedTime(call.Began, started);
            if (left <= TimeSpan.Zero)
            {
                return OutOfTime();
            }
            TimeSpan timeout = call.Retries && _attemptTimeout < left ? _attemptTimeout : left;
            Exchange exchange = await _sender.SendAsync(call.Target, call.IdempotencyKey, call.Body, fresh, timeout, cancellationToken).ConfigureAwait(false);

            Failure failure;
            Outcome outcome;
            if (exchange.Answer is { } answer)
            {
                if (answer.Read(out failure) is { } decision)
                {
                    return new Ending(decision, null);
                }
                outcome = Outcome.Response;
            }
            else if (exchange.TimedOut)
            {
                failure = new Failure(Reason.Timeout, $"LexQ did not answer within the {Milliseconds(timeout)} ms attempt timeout");
                outcome = Outcome.Timeout;
            }
            else
            {
                failure = new Failure(Reason.Connection, $"Could not reach LexQ: {exchange.Problem}");
                outcome = Outcome.Connection;
            }
            var attempt = new Attempt(outcome, failure.Status, failure.ErrorCode, _clock.GetElapsedTime(started));
            made.Add(attempt);
            cancellationToken.ThrowIfCancellationRequested();
            if (exchange.TimedOut && timeout == left)
            {
                return OutOfTime();
            }
            if (!call.Retries || made.Count == Contract.MaxAttempts)
            {
                return End(failure);
            }
            TimeSpan? wait = Retry.Wait(attempt, made.Count, resent, exchange.Answer?.RetryAfter, _clock.GetUtcNow(), _random);
            if (wait is null || wait >= call.Deadline - _clock.GetElapsedTime(call.Began))
            {
                return End(failure);
            }
            if (Retry.MayHaveRun(attempt))
            {
                resent = true;
                // From here on, another lost connection ends the call. An unused connection may already be lost
                // too, because of what broke this one or caused the 502 or 504, so each later attempt opens its
                // own. When no connection opened here, an unused one is the better choice.
                fresh = exchange.HadConnection;
            }
            await Task.Delay(wait.Value, _clock, cancellationToken).ConfigureAwait(false);
        }

        Ending OutOfTime() => End(new Failure(Reason.Deadline, $"LexQ did not answer within the {Milliseconds(call.Deadline)} ms deadline"));

        Ending End(Failure failure) => new(null, new LexqException(failure, made.AsReadOnly(), call.IdempotencyKey));
    }

    private static string Milliseconds(TimeSpan time) => Math.Round(time.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);

    private static TimeSpan Time(TimeSpan value, string option, string parameter) =>
        value > TimeSpan.Zero && value <= s_longestTime
            ? value
            : throw new ArgumentOutOfRangeException(parameter, $"{option} must be more than 0 and at most 1 day");
}
