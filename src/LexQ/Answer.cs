using System.Globalization;

namespace LexQ;

/// <summary>LexQ's answer to one attempt.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="RetryAfter">The Retry-After header, or null without one.</param>
/// <param name="Body">The body, or null when it is larger than the client reads.</param>
internal sealed record Answer(int Status, string? RetryAfter, ReadOnlyMemory<byte>? Body)
{
    private static readonly string s_tooLarge = string.Create(CultureInfo.InvariantCulture, $" with a body larger than {Contract.MaxResponseBytes} bytes");

    /// <summary>
    /// Returns the decision that the answer carries, or null and the failure of an answer that is not a
    /// decision.
    /// </summary>
    internal Decision? Read(out Failure failure)
    {
        failure = null!;
        string? problem = ReadBody(out Dictionary<string, object?>? body);
        Decision? decision = null;
        if (body is not null)
        {
            decision = ReadResult(body, out problem);
        }
        if (decision is not null)
        {
            return decision;
        }
        if (Status is >= 300 and < 400)
        {
            problem = ", a redirect, which the client does not follow";
        }

        string? errorCode = Token(body?.GetValueOrDefault("errorCode"), Contract.MaxErrorCodeLength);
        string message = string.Create(CultureInfo.InvariantCulture, $"LexQ answered {Status}{(errorCode is null ? "" : " ")}{errorCode}{problem}");
        if (body?.GetValueOrDefault("message") is string text && LogText.OneLine(text, Contract.MaxMessageLength) is { Length: > 0 } line)
        {
            message += ": " + line;
        }
        // Only an answer that reports a failure carries the trace ID of a failed execution.
        object? traceId = body?.GetValueOrDefault("result") is "ERROR" && body.GetValueOrDefault("data") is Dictionary<string, object?> data
            ? data.GetValueOrDefault("traceId")
            : null;
        failure = new Failure(Reason.Response, message) { Status = Status, ErrorCode = errorCode, TraceId = Token(traceId, Contract.MaxTraceIdLength) };
        return null;
    }

    // Returns null when the body holds a JSON object, or else what keeps the client from reading one.
    private string? ReadBody(out Dictionary<string, object?>? body)
    {
        body = null;
        if (Body is not { } bytes)
        {
            return s_tooLarge;
        }
        if (BodyReader.Read(bytes.Span, out object? document) is { } problem)
        {
            return problem;
        }
        body = document as Dictionary<string, object?>;
        return body is null ? " with JSON that is not an object" : null;
    }

    // Returns the decision in the body. Without one, the problem says what is wrong with the answer, or
    // is null when the status alone says that the call failed.
    private Decision? ReadResult(Dictionary<string, object?> body, out string? problem)
    {
        bool succeeded = Status is >= 200 and < 300;
        if (body.GetValueOrDefault("result") is not "SUCCESS")
        {
            problem = succeeded ? " without result SUCCESS" : null;
            return null;
        }
        if (!succeeded)
        {
            problem = " with result SUCCESS, which only a 2xx status can carry";
            return null;
        }
        if (body.GetValueOrDefault("data") is not Dictionary<string, object?> data)
        {
            problem = " with result SUCCESS but no data";
            return null;
        }
        var decision = Decision.Read(data, out problem);
        problem = problem is null ? null : " with result SUCCESS but a decision " + problem;
        return decision;
    }

    // Returns the value when it is a string of 1 to longest ASCII letters, digits, hyphens, or
    // underscores, the form of the error codes and the trace IDs that an error keeps.
    private static string? Token(object? value, int longest) =>
        value is string text && text.Length > 0 && text.Length <= longest && text.All(each => char.IsAsciiLetterOrDigit(each) || each is '-' or '_') ? text : null;
}
