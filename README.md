# LexQ .NET SDK

The .NET client for the [LexQ](https://lexq.io) execution API. It needs .NET 10 or later and
no other package.

```sh
dotnet add package LexQ
```

The [Execution API reference](https://docs.lexq.io/api/execution) describes the API this
package calls, and
[When LexQ Is Slow or Unavailable](https://docs.lexq.io/api/execution#when-lexq-is-slow-or-unavailable)
covers what to do when a call fails.

Your backend sends facts, such as an order's amount, and LexQ evaluates your rules and
returns the decision. This package makes that call, with four safeguards:

- Every call has a deadline that covers its retries.
- An attempt that times out or hits a temporary error is sent again with the same
  `Idempotency-Key`. If LexQ has already finished an earlier attempt successfully, it
  returns that result instead of running the decision again, unless a fault on LexQ's side
  keeps it from finding that result. LexQ may have run an attempt that timed out, lost its
  connection, or got a `502` or `504`, so these failures share one retry per call. An
  attempt that could not connect, or got back something other than an HTTP answer the
  client can read, such as a `101`, counts as one of them. After a `503`, a `429`, or
  `I-002`, the call tries again while its deadline and the limit of 4 attempts allow. In an
  organization that uses
  [Fail-open](https://docs.lexq.io/glossary#billing-and-infrastructure), LexQ keeps
  running calls through some outages in its own infrastructure. If the first attempt or a
  retry arrives during an outage that keeps LexQ from checking whether the key is already
  in use, a retry that arrives before LexQ has finished an earlier attempt may run the
  decision again and be billed as a new call.
- A circuit breaker stops calling LexQ for a while when calls keep failing.
- Every call requires a fallback, which returns the value your service uses when the call
  fails.

[spec/SPEC.md](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/spec/SPEC.md) spells
out each safeguard and how the package reads LexQ's responses. It is an unchanged copy of
one version of the LexQ SDK specification.
[CONTRACT.md](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/CONTRACT.md) says which
version that is, where the package does not yet do what that version says, and how the
specification maps onto .NET.

## Usage

Run the client on a server. `LexqClient` refuses to start in a web page, as in Blazor
WebAssembly, and in Android, iOS, tvOS, Mac Catalyst, and watchOS apps, where the API key
would reach every user of the page or the app. Keep it out of a desktop app, or any other app
that runs on its users' own machines, for the same reason. The client starts there, because
it cannot tell such an app from a server.

```csharp
using LexQ;

// Create one client and share it: its circuit breaker and connections belong to it.
// In ASP.NET Core: builder.Services.AddSingleton(new LexqClient(apiKey));
public sealed class Checkout(LexqClient client)
{
    /// <summary>Returns what to charge for an order, and whether a rule blocked it.</summary>
    public async Task<(LexqDecimal Charge, bool Blocked)> ChargeAsync(
        string groupId, string orderId, string customerKey, decimal amount,
        CancellationToken cancellationToken = default)
    {
        var result = await client.ExecuteAsync(
            groupId,
            new Dictionary<string, object?> { ["paymentAmount"] = amount, ["customerTier"] = "VIP" },
            // What your service does when the call fails: here, charge the full amount.
            error => amount,
            new ExecuteOptions
            {
                // A/B routing reads trafficKey from the contexts. In the facts it is ignored.
                // Make it a surrogate key or a keyed hash, never an email address or a phone number.
                // Send it as a string: as JSON numbers, 109 and 109.0 can get different versions.
                Contexts = new Dictionary<string, object?> { ["trafficKey"] = customerKey },
                IdempotencyKey = $"checkout-{orderId}",
            },
            cancellationToken);

        if (result.Decision is not { } decision)
        {
            // result.Error says why the call failed.
            return (result.Value, false);
        }

        // Store decision.TraceId with the order.
        // A rule that changed paymentAmount put the new value in MutatedFacts.
        LexqDecimal charge = decision.MutatedFacts.GetValueOrDefault("paymentAmount") is LexqDecimal changed
            ? changed
            : amount;
        // A BLOCK action does not fail the call. It sets isBlocked: true in one of the layers.
        bool blocked = new[] { decision.GeneratedVariables, decision.MutatedFacts, decision.InputFacts }
            .Any(layer => layer.GetValueOrDefault("isBlocked") is true);
        // decision.DecisionTraces says why each rule LexQ evaluated fired or did not.
        return (charge, blocked);
    }
}
```

`ExecuteAsync` returns an `ExecuteResult`. Its `Decision` carries LexQ's `data` as it came
back. `Decision.Data` holds every field, including any that LexQ adds later, and each field
that the [Execution API reference](https://docs.lexq.io/api/execution) shows in `data` for
single-group execution is also a property of `Decision`. The facts come in three layers:
`InputFacts` as LexQ received them, `MutatedFacts` with the new value of each fact the
request sent that a rule changed, and `GeneratedVariables` with the keys the request did not
send, such as a `SET_FACT` target. A `MUTATE_FACT` that changes `paymentAmount` also adds
`paymentAmount__delta` to `GeneratedVariables`: the net change from the value the request
sent, not the new value. The property for a layer, the contexts, or a trace list is empty
when LexQ leaves it out or sends `null`.

To send a decision's facts in a later call, take each value from `MutatedFacts` or
`GeneratedVariables` when it is there and from `InputFacts` otherwise, and leave out
`isBlocked` and the keys that end in `__delta`. LexQ answers `400` (`P-068`) when a key
that ends in `__delta` is directly under `facts`, and the fallback runs. Send an earlier
block under another key, such as `previouslyBlocked`: a request that sends
`isBlocked: true` looks blocked whether or not a rule blocked it.

Every number in a decision's facts, contexts, and traces is a `LexqDecimal`, which holds the
text LexQ wrote, so `1.50` stays `1.50`. `TotalProcessingTimeMs` is a `long`. Compare two
numbers with `==`, `<`, or `CompareTo`, which go by value: `20` equals `20.0`. To calculate
with one, convert it with `(decimal)number`, which throws an `OverflowException` when a
`decimal` cannot hold the number exactly. To send an exact amount, pass a `decimal`, or a
`LexqDecimal` from `LexqDecimal.Parse` when the amount has more digits than a `decimal`
holds. A `double` goes out as its `ToString()` writes it in the invariant culture, so `0.1`
goes out as `0.1` and `0.0000001` as `1E-07`.
[CONTRACT.md](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/CONTRACT.md#rules-only-net-has)
lists the types that the facts and the contexts can hold, and what the client refuses. A
string such as `"150000"` stays a string, and when an enabled rule reads a fact registered as
NUMBER, LexQ can answer it with `400` (`P-060`).

To send a fact you have no value for, put `null` in its place. LexQ keeps the key, but a
condition on a `null` value does not match, even in a rule that blocks. Make sure the group
still decides such a request, as
[When an input is null](https://docs.lexq.io/guides/policy-rules#when-an-input-is-null)
shows. If an enabled rule reads a key that the facts leave out, LexQ answers `400`
(`P-015`) and the call uses the fallback.
[Required vs Optional Facts](https://docs.lexq.io/guides/fact-definitions#required-vs-optional-facts)
says which keys a request must send, and what happens when a `MUTATE_FACT` target is
`null`.

LexQ stores the whole `contexts` object and the idempotency key with the execution, so keep
personal data out of both. An idempotency key is one or more printable ASCII characters
with no space at either end, and LexQ takes up to 255 of them, so hash an ID that is longer
or not ASCII.

By default a call has a 15-second deadline and 10 seconds per attempt. Set `Deadline` in
`ExecuteOptions` for a request that cannot wait that long. Keep the deadline longer than it
takes to open a connection to LexQ and get an answer: a call that finds no open connection
free has to open one first. The deadline covers every attempt and every wait between them,
but not the fallback. When the deadline runs out after a request was sent, LexQ may still
finish and bill that decision. If it succeeded, repeating the call within 24 hours with the
error's `IdempotencyKey` returns it instead of running it again, unless a fault on LexQ's
side keeps LexQ from finding it.
[Retrying a Failed Call](https://docs.lexq.io/api/execution#retrying-a-failed-call) says
what a repeat gets otherwise.

Canceling the `CancellationToken` of a call stops the attempt in flight. The task then ends
as canceled, so awaiting it throws an `OperationCanceledException`, and the fallback does not
run. Such a call does not report its idempotency key. When you may cancel a call but still
want its decision, pass your own key with `IdempotencyKey`: if the decision succeeded,
repeating the call with that key within 24 hours returns it, unless a fault on LexQ's side
keeps LexQ from finding it.

A call that makes an attempt counts toward the circuit breaker when its deadline runs out,
or its last attempt times out, cannot connect, loses its connection, gets back something
other than an HTTP answer the client can read, such as a `101` that switches protocols, or
gets a 5xx that does not carry `P-003`. `P-003` means an action of one of your rules
failed, not that LexQ is down. By default, after 5 counted calls in a row, calls go
straight to the fallback for 10 seconds, and then one trial call goes through while the
others still get the fallback. If the trial counts, the breaker opens again. If the trial
ends with an answer that does not count, the breaker closes. If the trial makes no attempt
or is canceled, the next call is the trial.

The fallback receives a `LexqException`. `Reason` says why the call ended without LexQ's
decision, and `Status` and `ErrorCode` hold the HTTP status and `errorCode` of the answer
that ended the call, if an answer did. When that answer reports a failed execution that
LexQ recorded, such as one that got `P-015`, `TraceId` holds the trace ID of its record:
store it as you would a decision's `TraceId`. A `500` with `C-004` carries no trace ID.
`Attempts` lists every attempt, and `IdempotencyKey` holds the key the call used, unless
the key itself was refused. The message is one line and can include LexQ's own message.
The client itself puts neither the API key nor a raw response body in it. When the client
refuses a value in the facts or the contexts, the message names it by its key path, such as
`facts.items[3]`, instead of quoting it. The package logs nothing itself. `ToString()` of a
decision returns only its trace ID, and that of a result its source with the trace ID or the
reason. A logger that writes out every property of an object writes the facts too.

`ExecuteAsync` throws at once when an argument is missing or out of range, such as an empty
group ID, and reads the facts and the contexts before it returns its task.

The fallback can be async when it returns a `Task`, not a `ValueTask`. It can throw when your
service must not go on without a decision, as for a transfer, and awaiting the call then
throws that exception. Put the return type in front of a lambda that only throws, because the
compiler cannot infer the type of its value: `decimal (error) => throw error` or
`async Task<decimal> (error) => { await LogAsync(error); throw error; }`. The fallback runs on
the calling thread when the call ends without waiting for anything, as it does while the
circuit breaker is open, and otherwise on a thread-pool thread, outside the caller's
synchronization context.

One client is safe to call from many threads at once, and those calls share its circuit
breaker and its connections. The client keeps a connection open after an answer, and closes
it when no call uses it for 30 seconds. It connects through the proxy that .NET finds in
environment variables such as `HTTPS_PROXY` or in the settings of the system. The options and
their defaults are in `LexqClientOptions` and `ExecuteOptions`.

## Development

The tests need the .NET 10 SDK or later:

```sh
dotnet test
```

They also check that the copies in `spec/` match the SHA-256 values in `spec/spec.lock`,
that `CONTRACT.md` names the version the lock records, and that `src/LexQ/Contract.cs` is
what `dotnet run scripts/GenerateContract.cs` writes from `spec/values.json`.

## Maintenance

I'm Sanghyun Park, and I maintain this package. I write most of it with AI coding
tools, mainly Claude Code. I decide each change, read every commit and diff before I
push it, and merge every pull request myself. Dependabot pushes its own branches to
propose new versions of the CI actions and of the packages that the build and the tests
use, and I read those changes before I merge them. The rules for changing the package are in
[CONTRIBUTING.md](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/CONTRIBUTING.md).

## Security

Report a vulnerability privately, as described in
[SECURITY.md](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/SECURITY.md).

## License

[Apache-2.0](https://github.com/lexq-io/lexq-sdk-dotnet/blob/v0.1.1/LICENSE)
