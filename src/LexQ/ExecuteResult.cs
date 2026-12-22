namespace LexQ;

/// <summary>Whether a result holds LexQ's decision or the fallback's value.</summary>
public enum Source
{
    /// <summary>The result holds LexQ's decision.</summary>
    Lexq,

    /// <summary>The result holds the value the fallback returned.</summary>
    Fallback,
}

/// <summary>
/// What <see cref="LexqClient"/> returns for a call: LexQ's decision, or the value the fallback
/// returned with the error that sent the call to it.
/// </summary>
/// <typeparam name="T">The type of the fallback's value.</typeparam>
public sealed class ExecuteResult<T>
{
    private readonly T? _value;

    internal ExecuteResult(Decision decision)
    {
        Source = Source.Lexq;
        Decision = decision;
    }

    internal ExecuteResult(T value, LexqException error)
    {
        Source = Source.Fallback;
        _value = value;
        Error = error;
    }

    /// <summary>Whether the result holds LexQ's decision or the fallback's value.</summary>
    public Source Source { get; }

    /// <summary>
    /// LexQ's decision when the source is <see cref="Source.Lexq"/>, and null otherwise.
    /// </summary>
    public Decision? Decision { get; }

    /// <summary>What the fallback returned.</summary>
    /// <exception cref="InvalidOperationException">The result holds LexQ's decision.</exception>
    public T Value => Source == Source.Fallback
        ? _value!
        : throw new InvalidOperationException("The result holds LexQ's decision, so there is no value of the fallback. Read Decision instead");

    /// <summary>
    /// Why the fallback ran when the source is <see cref="Source.Fallback"/>, and null otherwise.
    /// </summary>
    public LexqException? Error { get; }

    /// <summary>
    /// Returns the source of the result with the decision's trace ID or the error's reason, and no fact.
    /// Code that writes the properties of the result instead, as some loggers do, can write facts.
    /// </summary>
    public override string ToString() => Decision is null
        ? $"ExecuteResult {{ Source = {Source}, Reason = {Error!.Reason} }}"
        : $"ExecuteResult {{ Source = {Source}, Decision = {Decision} }}";
}
