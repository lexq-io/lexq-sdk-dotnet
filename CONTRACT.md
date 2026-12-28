# Client contract

The .NET client follows v0.3.0 of the LexQ SDK specification. The specification's version
numbers are separate from the client's. [spec/SPEC.md](spec/SPEC.md) is an unchanged copy
of that version and says what the client must do when it calls LexQ. This file lists where
the client does not yet do what that version says, and it maps the specification onto .NET.

## Not followed yet

Until an item is closed, the client does what the item says instead.

- **Where the client starts** ([Sending a request](spec/SPEC.md#sending-a-request)): the
  client tells where it runs by `OperatingSystem` alone. A program built for WebAssembly can
  run in a web page or in Node.js, and `OperatingSystem` reports `Browser` in both, so the
  client also refuses to start in Node.js, which can be a server.
- **An answer to a request that is still going out**
  ([Connections](spec/SPEC.md#connections)): .NET reads the answer only once
  the request has gone out. If a server answers early, stops reading, and leaves the
  connection open, a large request never goes out whole, and the attempt times out. LexQ takes
  a body of at most 1 MB. If the server closes the connection instead, the client gets the
  answer, unless the operating system drops it first, and then the attempt fails as
  `connection`. In the client's tests, Linux and macOS never drop one.
- **An answer that no request asked for** ([Connections](spec/SPEC.md#connections)): behind a
  proxy whose URL starts with `https://`, the client does not notice such an answer while only
  a part of its first TLS record has arrived. The next call on that connection then takes the
  answer for its own.
- **Lists without a fixed order** ([Errors](spec/SPEC.md#errors)): the client goes by the type
  of a collection, so it sends some whose order can differ from run to run, such as the `Keys`
  and `Values` of a `ConcurrentDictionary`, which are lists to .NET.

## Language mapping

| What the specification leaves to each SDK | The .NET client |
|---|---|
| The shape of a call | `ExecuteAsync` returns a `Task<ExecuteResult<T>>`, where `T` is the type of the fallback's value. In the result, `Decision` holds LexQ's decision, or `Value` holds the fallback's value and `Error` the error. `Value` throws an `InvalidOperationException` in a result that holds a decision. The fallback is a function that returns a `T` or, for a second overload, a `Task<T>`. A lambda that only throws, or that only returns `null` or `default`, fits both, so it must name its return type, as in `decimal (error) => throw error`. An async lambda that only throws compiles without one, and `T` is then `Task`. The fallback runs on the thread that called `ExecuteAsync` when the call ends without waiting for anything, and on a thread-pool thread otherwise. If the fallback throws, awaiting the task throws that exception, also when `T` is `Task`, because the client waits for a value that is a `Task` to end. It does not wait for a `ValueTask`, which becomes the value of the result. The fallback is a required parameter, so a call without one does not compile, and a test compiles such a call and fails if the compiler accepts it. |
| The error type, and how a programming error is reported | The fallback receives a `LexqException`, which the client itself never throws. A programming error makes the constructor or `ExecuteAsync` throw before anything is sent, and `ExecuteAsync` throws it at once, not through its task: an `ArgumentNullException` for a missing API key, group ID, facts, or fallback, an `ArgumentOutOfRangeException` for a deadline, an attempt timeout, or a cool-down of 0 or less, or of more than 1 day, or for a threshold below 1, and an `ArgumentException` for an API key or a base URL the client cannot use, or a group ID that the specification rules out. After `Dispose`, `ExecuteAsync` throws an `ObjectDisposedException`. Where the client refuses to start, the constructor throws a `PlatformNotSupportedException`. |
| How it writes the reasons and the two values of `source` | As the constants of two enums. `Reason` has `BreakerOpen`, `InvalidInput`, `Deadline`, `Timeout`, `Connection`, and `Response`, and `Source` has `Lexq` and `Fallback`. When a version of the specification adds a reason, the client adds a constant to `Reason`, and [CONTRIBUTING.md](CONTRIBUTING.md) counts that as a breaking change. |
| The exact decimal type, and how to compare two numbers by value | `LexqDecimal`, a struct that holds the text LexQ wrote, so `1.50` stays `1.50`. A `decimal` holds at most 29 digits. Compare two numbers with `==`, `<`, `Equals`, or `CompareTo`, which go by value: `20` equals `20.0`, and both have the same hash code. To calculate with one, convert it with `(decimal)number`, which throws an `OverflowException` when a `decimal` cannot hold the value exactly. A `decimal`, a `BigInteger`, and an integer of up to 64 bits convert to a `LexqDecimal` implicitly, and `LexqDecimal.Parse` makes one from a text of at most 10,000 characters, as many as the client reads in a number from LexQ. `TotalProcessingTimeMs` is a `long`. |
| The text it writes for a number that carries no text of its own | A `double` or a `float` goes out as its `ToString()` writes it in the invariant culture, whatever culture the program runs in, so `0.1` goes out as `0.1`, `150000.0` as `150000`, `0.0001` as `0.0001`, `0.00001` as `1E-05`, `0.0000001` as `1E-07`, `1e16` as `10000000000000000`, `1e17` as `1E+17`, and negative zero as `-0`. A `decimal` goes out with its scale and without an exponent, so `1.50m` goes out as `1.50` and `0.0000001m` as `0.0000001`. An integer goes out as its decimal digits. |
| The cancellation mechanism | The `CancellationToken` of the call. When it is canceled, the client stops the attempt in flight and the task ends as canceled, without the fallback. Awaiting it throws an `OperationCanceledException` that holds the caller's token. A decision that arrived before the cancellation is returned. The client does not cancel a fallback that runs. |
| Where it refuses to start | The constructor throws where `OperatingSystem` reports `Browser`, as in Blazor WebAssembly, or `Android`, `iOS`, `tvOS`, `MacCatalyst`, or `watchOS`. It also carries an `UnsupportedOSPlatform` attribute for each, with which the .NET SDK warns (CA1416) about code that creates a client in a project built for one of them. A desktop app looks like a server to the client, so the client starts there, and the documentation says to keep the client out of desktop apps. |
| How a field LexQ adds later reaches the caller | `Decision.Data` keeps every field of LexQ's `data` in a dictionary, nested objects and lists included, so a field LexQ adds, even one inside a trace, reaches the caller before the client names it. When a later release makes such a field a property of `Decision`, that property is null where LexQ leaves the field out or sends `null`. A trace is a dictionary, so any value of a LexQ enum, `null` included, arrives in it. |
| Which collections it refuses because it cannot rely on their order | Every collection that is not a dictionary, a list, or an array, such as a `HashSet`, a `Queue`, the `Values` of a `Dictionary`, or what `Where` returns. An `ImmutableHashSet` of strings can list them in another order each time a program runs. A dictionary goes out as a JSON object, whose key order LexQ ignores. |
| Which key names could change how its own objects behave or which types its parser creates, and how it keeps them ordinary keys | None. The client's JSON reader creates only dictionaries, lists, strings, `LexqDecimal` values, bools, and null, and never picks a type by a key, so `$type` is an ordinary key. |
| How one client is shared across concurrent calls | A service creates one client and shares it. The client is safe to use from many threads at once, and those calls share its breaker and the connections it keeps open between calls. `Dispose` closes the ones that no call is using, and a call that is running closes its connection when it ends. |
| The version of HTTP it uses with LexQ, and how it follows [Connections](spec/SPEC.md#connections) | HTTP/1.1 only. See **HTTP** under [Rules only .NET has](#rules-only-net-has). |
| Any rule that only its language has | See [Rules only .NET has](#rules-only-net-has). |

## Rules only .NET has

**Values.** The facts and contexts can hold:

- null, strings, bools, `LexqDecimal`, `decimal`, `double`, and `float` values, and integers: the
  types from `sbyte` to `UInt128`, `nint`, `nuint`, and `BigInteger`
- dictionaries: any `IDictionary`, `IDictionary<string, object?>`, or
  `IReadOnlyDictionary<string, object?>` whose keys are strings
- lists: any `IList`, `IList<object?>`, or `IReadOnlyList<object?>`, such as every array with
  one dimension, except collections of bytes and arrays with more dimensions
- a `JsonElement`, which is what `JsonSerializer` makes of a JSON value that it reads as an
  `object`. A number in it goes out as the text it was read from.

Any other value fails the call as `invalid_input`: an enum, a `char`, a `DateTime`, a `Guid`, a
`Half`, a `byte[]` or another collection of bytes, an array with more dimensions, a `JsonNode`,
and a record or any other object. Convert it first, for example a `Guid` with `ToString()` and
a `DateTime` with `ToString("O")`. These fail the same way:

- NaN and infinity, and a `JsonElement` that holds no value.
- A dictionary or a list whose type has none of the interfaces above, such as the result of
  `Enumerable.Range`, which is an `IReadOnlyList<int>` but no `IList`. `ToDictionary()` and
  `ToList()` make one that goes out.
- A dictionary that gives the same key twice, a dictionary or a list that contains itself, and
  one that would nest the request body more than 32 levels deep.
- Facts or contexts that throw an exception while the client reads them, such as a dictionary
  that another thread changes. The error names at most the type of the exception, because its
  message can hold a value.

The client reads the facts and contexts before `ExecuteAsync` returns. The keys of an object go
out in the order in which its dictionary lists them. Two processes can list the same keys in
different orders, but LexQ ignores that order when it compares a repeated request, and every
attempt of a call sends the same bytes.

**Surrogates.** A .NET string can hold an unpaired surrogate. `System.Text.Json` writes U+FFFD
in its place, and throws when it reads the escape of one as a string, so the client reads and
writes JSON with its own code.

**HTTP.** The client creates a `SocketsHttpHandler` for each of its connections. The handler
follows no redirect, keeps no cookies, and asks for no compressed answer.

- The client uses HTTP/1.1 only. Over HTTP/2, all calls of a client would share one connection,
  and every one of them would wait when a network device drops it.
- When a kept connection fails after a request went out on it, the handler does not send the
  request again by itself, which a test checks. So every attempt is one that the client counts.
- When an open connection breaks, brings a `101`, or brings no whole answer in time, or when the
  answer is a `502` or `504` without `I-002`, each later attempt of the call opens a new
  connection. One that was open before can be broken too, and the call has no second retry for
  that. When the connection that failed was one the client had kept, the client also closes the
  unused connections that have had no answer since the failed attempt began. A canceled attempt
  closes no other connection.
- Once any part of an answer arrives on a connection that no attempt is using, the client does
  not use that connection again, except as [Not followed yet](#not-followed-yet) says. Over
  HTTP/1.1, an answer does not say which request it is for, so the client cannot recognize an
  answer that nobody asked for once the next request is on its way.
- The client keeps up to 64 connections open between calls. It closes one that no call uses for
  30 seconds, and sends no new request on one that is 5 minutes old, so that it follows LexQ to
  a new address.
- The client reads at most 16 MiB of headers for one request, so that they cannot fill the memory
  of the program. The headers of each `100` and of each `102` to `199` before the final answer
  count too. An attempt that gets more fails as `connection`.
- For an `https` base URL, the client connects through the proxy that `HttpClient.DefaultProxy`
  holds. By default, that is the one in the environment variables `HTTPS_PROXY` or `ALL_PROXY`,
  except for the hosts in `NO_PROXY`. When none of `HTTPS_PROXY`, `ALL_PROXY`, and `HTTP_PROXY` is
  set, it is the one in the settings of Windows or macOS. For an `http` base URL, which is on the
  same machine, the client uses no proxy.
- A call that opens a connection waits for that one, even when another becomes free. A connection
  that is still opening closes when its attempt ends.
- Connections that open at the same time share one lookup of the host. On Linux and macOS, a
  lookup holds a thread of the .NET thread pool until the system answers.
- The client's requests are not in .NET's HTTP metrics, such as `http.client.request.duration`.
  For each handler, .NET 11 adds counters to them that stay until the process ends, so each
  connection would take memory for good. The older event counters of `System.Net.Http`, such as
  `requests-started`, do count the client's requests.
- The client adds no `traceparent` header and makes no `Activity` for a request, and the events
  that .NET's HTTP code writes about one do not hold the API key. Two other event sources write
  bytes of each connection, which can include the API key, to a program that turns them on:
  `Private.InternalDiagnostics.System.Net.Sockets` for `http`, and
  `Private.InternalDiagnostics.System.Net.Security` for `https`.
- The client itself does not use the caller's `SynchronizationContext`, so code that cannot await
  can block on the task, as long as its fallback does not await. When a service blocks many threads
  of the .NET thread pool this way, a call can end after its deadline, because the client needs a
  free thread of the pool.

**Text.** In a key path in an error message, the client also escapes each code point that the
version of .NET it runs on leaves unassigned (`Cn`), because a later version of Unicode can make
it a format character. In LexQ's message, a run of them becomes one space.

**Logs.** The `ToString()` of a `Decision` returns only its trace ID, and that of an
`ExecuteResult` its source with the trace ID or the reason. A logger that writes out every
property of either one writes the facts too, and so does `JsonSerializer` with a `Decision`. To
store a decision as JSON, serialize its `Data`, which holds each field once. For Native AOT, name
these types in the `JsonSerializerContext`: `IReadOnlyDictionary<string, object?>`,
`IReadOnlyList<object?>`, `LexqDecimal`, `bool`, and `long`. Serializing an `ExecuteResult` that
holds a decision throws, because its `Value` does.
