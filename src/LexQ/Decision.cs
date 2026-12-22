namespace LexQ;

/// <summary>LexQ's decision.</summary>
/// <remarks>
/// A JSON object in it is an <c>IReadOnlyDictionary&lt;string, object?&gt;</c>, a JSON list an
/// <c>IReadOnlyList&lt;object?&gt;</c>, and a number a <see cref="LexqDecimal"/> that keeps the text
/// LexQ wrote. The properties hold what the Execution API reference shows, and <see cref="Data"/>
/// holds every field LexQ sent, including any that LexQ added later. The property for a layer, the
/// contexts, or a trace list is empty when LexQ left it out or sent null. An answer without a
/// <c>traceId</c>, an <c>executedAt</c>, or a <c>totalProcessingTimeMs</c> is not a decision, and
/// ends the call with the fallback.
/// </remarks>
public sealed class Decision
{
    private Decision(
        IReadOnlyDictionary<string, object?> data,
        string traceId,
        string executedAt,
        long totalProcessingTimeMs,
        IReadOnlyDictionary<string, object?>[] layers,
        IReadOnlyList<IReadOnlyDictionary<string, object?>>[] traces)
    {
        Data = data;
        TraceId = traceId;
        ExecutedAt = executedAt;
        TotalProcessingTimeMs = totalProcessingTimeMs;
        InputFacts = layers[0];
        InputContexts = layers[1];
        MutatedFacts = layers[2];
        GeneratedVariables = layers[3];
        ExecutionTraces = traces[0];
        DecisionTraces = traces[1];
    }

    /// <summary>
    /// The execution's audit handle. Store it with the record the decision applies to.
    /// </summary>
    public string TraceId { get; }

    /// <summary>When LexQ made the decision, as LexQ wrote it.</summary>
    public string ExecutedAt { get; }

    /// <summary>How long LexQ took, in milliseconds.</summary>
    public long TotalProcessingTimeMs { get; }

    /// <summary>The facts as LexQ received them.</summary>
    public IReadOnlyDictionary<string, object?> InputFacts { get; }

    /// <summary>The contexts as LexQ received them.</summary>
    public IReadOnlyDictionary<string, object?> InputContexts { get; }

    /// <summary>The new value of each fact the request sent that a rule changed.</summary>
    public IReadOnlyDictionary<string, object?> MutatedFacts { get; }

    /// <summary>
    /// The keys the request did not send, such as a <c>SET_FACT</c> target, and keys that only
    /// describe the decision, such as <c>paymentAmount__delta</c>. When a <c>BLOCK</c> action ran and
    /// the request did not send <c>isBlocked</c>, it holds <c>isBlocked</c>, which is true.
    /// </summary>
    public IReadOnlyDictionary<string, object?> GeneratedVariables { get; }

    /// <summary>
    /// The rules LexQ evaluated. Each entry says whether the rule matched, and holds the rule's
    /// actions, whether or not they ran.
    /// </summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> ExecutionTraces { get; }

    /// <summary>Why each rule LexQ evaluated fired or did not.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> DecisionTraces { get; }

    /// <summary>
    /// Every field of LexQ's <c>data</c> under the name LexQ gives it. In it,
    /// <c>totalProcessingTimeMs</c> is a <see cref="long"/>, and every other number a
    /// <see cref="LexqDecimal"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Data { get; }

    /// <summary>
    /// Returns the trace ID and no fact. Code that writes the properties of the decision instead, such as
    /// <c>JsonSerializer</c>, writes the facts too.
    /// </summary>
    public override string ToString() => $"Decision {{ TraceId = {LogText.OneLine(TraceId, Contract.MaxMessageLength)} }}";

    /// <summary>
    /// Returns the decision that the data of a 2xx answer with result SUCCESS holds, or null and what
    /// is wrong with the data, in words that never quote it. The decision keeps the dictionary.
    /// </summary>
    internal static Decision? Read(Dictionary<string, object?> data, out string? problem)
    {
        if (data.GetValueOrDefault("traceId") is not string { Length: > 0 } traceId)
        {
            problem = "without a traceId";
            return null;
        }
        if (data.GetValueOrDefault("executedAt") is not string { Length: > 0 } executedAt)
        {
            problem = "without executedAt";
            return null;
        }
        if (data.GetValueOrDefault("totalProcessingTimeMs") is not LexqDecimal milliseconds)
        {
            problem = "whose totalProcessingTimeMs is not a number";
            return null;
        }
        if (milliseconds.ToInt64() is not { } totalProcessingTimeMs)
        {
            problem = "whose totalProcessingTimeMs is not a whole number that fits in 64 bits";
            return null;
        }
        data["totalProcessingTimeMs"] = totalProcessingTimeMs;

        string[] names = ["inputFacts", "inputContexts", "mutatedFacts", "generatedVariables"];
        var layers = new IReadOnlyDictionary<string, object?>[names.Length];
        for (int index = 0; index < names.Length; index++)
        {
            switch (data.GetValueOrDefault(names[index]))
            {
                case null:
                    layers[index] = new Dictionary<string, object?>();
                    break;
                case Dictionary<string, object?> layer:
                    layers[index] = layer;
                    break;
                default:
                    problem = $"whose {names[index]} is not an object";
                    return null;
            }
        }

        names = ["executionTraces", "decisionTraces"];
        var traces = new IReadOnlyList<IReadOnlyDictionary<string, object?>>[names.Length];
        for (int index = 0; index < names.Length; index++)
        {
            object? value = data.GetValueOrDefault(names[index]);
            List<object?>? list = value as List<object?>;
            if ((value is not null && list is null) || list?.All(trace => trace is Dictionary<string, object?>) == false)
            {
                problem = $"whose {names[index]} is not a list of objects";
                return null;
            }
            traces[index] = list is null ? [] : [.. list.Cast<Dictionary<string, object?>>()];
        }
        problem = null;
        return new Decision(data, traceId, executedAt, totalProcessingTimeMs, layers, traces);
    }
}
