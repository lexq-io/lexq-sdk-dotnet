namespace LexQ;

/// <summary>Why a call ended with its fallback.</summary>
public enum Reason
{
    /// <summary>The circuit breaker is open, so nothing was sent.</summary>
    BreakerOpen,

    /// <summary>
    /// The client refused to send the request, because of a value in the facts or contexts or because
    /// of the idempotency key.
    /// </summary>
    InvalidInput,

    /// <summary>The call's deadline ran out before LexQ's whole answer arrived.</summary>
    Deadline,

    /// <summary>
    /// The last attempt did not get its whole answer within its own timeout, which ended before the
    /// call's deadline, and no retry followed.
    /// </summary>
    Timeout,

    /// <summary>
    /// The last attempt could not connect, its connection broke, or what came back was not an HTTP
    /// response the client can read.
    /// </summary>
    Connection,

    /// <summary>An answer came back that is not a decision.</summary>
    Response,
}

/// <summary>How a failed attempt ended.</summary>
public enum Outcome
{
    /// <summary>The whole answer did not arrive within the attempt's timeout.</summary>
    Timeout,

    /// <summary>
    /// The attempt could not connect, its connection broke, or what came back was not an HTTP
    /// response the client can read.
    /// </summary>
    Connection,

    /// <summary>An answer came back that is not a decision.</summary>
    Response,
}

/// <summary>
/// One failed attempt to reach LexQ. An attempt that gets a decision ends the call, so a
/// <see cref="LexqException"/> never lists one.
/// </summary>
public sealed class Attempt
{
    internal Attempt(Outcome outcome, int? status, string? errorCode, TimeSpan duration)
    {
        Outcome = outcome;
        Status = status;
        ErrorCode = errorCode;
        Duration = duration;
    }

    /// <summary>How the attempt ended.</summary>
    public Outcome Outcome { get; }

    /// <summary>
    /// The HTTP status of the answer when the outcome is <see cref="Outcome.Response"/>, and null
    /// otherwise.
    /// </summary>
    public int? Status { get; }

    /// <summary>
    /// LexQ's <c>errorCode</c> in the answer, or null when the answer has none of the form the client
    /// keeps.
    /// </summary>
    public string? ErrorCode { get; }

    /// <summary>How long the attempt took.</summary>
    public TimeSpan Duration { get; }
}

/// <summary>
/// Why a call ended with its fallback. The client gives it to the fallback and never throws it. Its
/// message is one line and can include the message that LexQ sent. The client itself puts neither the
/// API key, nor a value from the facts or contexts, nor a raw response body in it.
/// </summary>
public sealed class LexqException : Exception
{
    internal LexqException(Failure failure, IReadOnlyList<Attempt> attempts, string? idempotencyKey)
        : base(failure.Message, failure.Reason == Reason.InvalidInput ? new ArgumentException(failure.Message) : null)
    {
        Reason = failure.Reason;
        Status = failure.Status;
        ErrorCode = failure.ErrorCode;
        TraceId = failure.TraceId;
        Attempts = attempts;
        IdempotencyKey = idempotencyKey;
    }

    /// <summary>Why the call ended.</summary>
    public Reason Reason { get; }

    /// <summary>
    /// The HTTP status of the answer the call ended on when the reason is
    /// <see cref="Reason.Response"/>, and null otherwise.
    /// </summary>
    public int? Status { get; }

    /// <summary>
    /// LexQ's <c>errorCode</c> in the answer the call ended on, or null when there is none of the form
    /// the client keeps.
    /// </summary>
    public string? ErrorCode { get; }

    /// <summary>
    /// The trace ID of the record that LexQ keeps of a failed execution in its execution history, or
    /// null when the answer the call ended on carries none. Store it as you would the
    /// <see cref="Decision.TraceId"/> of a decision.
    /// </summary>
    public string? TraceId { get; }

    /// <summary>Every attempt in order. It is empty when the call made none.</summary>
    public IReadOnlyList<Attempt> Attempts { get; }

    /// <summary>
    /// The idempotency key the call used, or null when the client refused the key the caller gave.
    /// </summary>
    public string? IdempotencyKey { get; }
}

/// <summary>What a <see cref="LexqException"/> says about the end of a call, besides its attempts and its key.</summary>
internal sealed record Failure(Reason Reason, string Message)
{
    internal int? Status { get; init; }

    internal string? ErrorCode { get; init; }

    internal string? TraceId { get; init; }
}
