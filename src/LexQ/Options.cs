namespace LexQ;

/// <summary>
/// The options of a <see cref="LexqClient"/>. The client reads them once, when it is created. A time
/// is more than 0 and at most 1 day.
/// </summary>
public sealed class LexqClientOptions
{
    /// <summary>
    /// The URL that calls go to, <c>https://api.lexq.io</c> by default. A path in it stays in front of
    /// the path of the API. Plain http is accepted only for <c>localhost</c>, <c>127.0.0.1</c>, and
    /// <c>[::1]</c>.
    /// </summary>
    public string BaseUrl { get; set; } = Contract.DefaultBaseUrl;

    /// <summary>
    /// How long a call can take, 15 seconds by default. The deadline covers every attempt and every
    /// wait between attempts, but not the fallback. A call that finds no open connection free opens one
    /// in that time too.
    /// </summary>
    public TimeSpan Deadline { get; set; } = Contract.DefaultDeadline;

    /// <summary>
    /// How long one attempt can take while retries are on, 10 seconds by default. It is cut to the time
    /// left before the deadline.
    /// </summary>
    public TimeSpan AttemptTimeout { get; set; } = Contract.DefaultAttemptTimeout;

    /// <summary>
    /// Whether a call tries again after a failure that may pass, true by default. With retries off, a
    /// call makes one attempt, which has the whole deadline.
    /// </summary>
    public bool Retries { get; set; } = true;

    /// <summary>
    /// Whether the client has a circuit breaker, true by default. While it is open, calls skip the
    /// network and end with their fallback.
    /// </summary>
    public bool Breaker { get; set; } = true;

    /// <summary>
    /// How many counted calls in a row open the circuit breaker, 5 by default. It is at least 1.
    /// </summary>
    public int BreakerThreshold { get; set; } = Contract.DefaultBreakerThreshold;

    /// <summary>
    /// How long the circuit breaker stays open before it lets a trial call through, 10 seconds by
    /// default.
    /// </summary>
    public TimeSpan BreakerCooldown { get; set; } = Contract.DefaultBreakerCooldown;
}

/// <summary>The options of one call.</summary>
public sealed class ExecuteOptions
{
    /// <summary>
    /// The contexts to send with the facts, or null to send none. LexQ stores the whole object with the
    /// execution, so keep personal data out of it. A/B routing reads its <c>trafficKey</c> from here:
    /// make it a surrogate key or a keyed hash, never an email address or a phone number. Send it as a
    /// string: LexQ routes a JSON number by the way it is written, so 109 and 109.0 can get different
    /// versions. In the facts, <c>trafficKey</c> is ignored.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Contexts { get; init; }

    /// <summary>
    /// The key that every attempt of the call sends, or null for one that the client makes. A key is
    /// one or more printable ASCII characters with no space at either end, and LexQ takes up to 255 of
    /// them. LexQ stores the key with the execution, so keep personal data out of it, and hash an ID that
    /// is longer or not ASCII.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>How long the call can take, or null for the client's deadline.</summary>
    public TimeSpan? Deadline { get; init; }

    /// <summary>Whether the call tries again after a failure that may pass, or null for what the client does.</summary>
    public bool? Retries { get; init; }
}
