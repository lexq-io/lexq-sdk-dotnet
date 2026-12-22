using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;

namespace LexQ;

/// <summary>What came of one attempt: an answer, or why no whole answer arrived.</summary>
/// <param name="Answer">The answer, or null when no whole one arrived.</param>
/// <param name="TimedOut">Whether the attempt ran out of time.</param>
/// <param name="Problem">What broke the attempt, when it did not run out of time.</param>
/// <param name="HadConnection">Whether a connection was open, whatever came of it.</param>
internal readonly record struct Exchange(Answer? Answer, bool TimedOut = false, string? Problem = null, bool HadConnection = false);

/// <summary>Makes the HTTP attempts of a client and keeps its connections.</summary>
internal sealed class Sender : IDisposable
{
    // The most connections a client keeps open between calls.
    internal const int MostKept = 64;

    // How long a connection stays open without a call.
    internal static readonly TimeSpan LongestUnused = TimeSpan.FromSeconds(30);

    // How old a connection gets. A new one goes to the address that LexQ has by then.
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    // The most kilobytes of headers that one request can get back: those of its answer and of every
    // interim answer in front of it. The 64 that .NET allows by default would end a call that gets
    // many interim answers.
    internal static readonly int MostHeaderKilobytes = Contract.MaxResponseBytes / 1024;

    private static readonly string s_userAgent = "lexq-sdk-dotnet/" + typeof(Sender).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private readonly string _apiKey;
    private readonly bool _usesProxy;
    private readonly LexqClient.Surroundings _surroundings;

    private readonly Lock _lock = new();
    // The connections that no attempt is using, in the order of their last answers.
    private readonly List<Connection> _unused = [];
    // How many answers the client got.
    private long _answers;
    // The host that was looked up last, and its addresses.
    private (string Host, Task<IPAddress[]> Addresses)? _lookup;
    private volatile bool _disposed;

    /// <param name="apiKey">The API key that every request carries.</param>
    /// <param name="usesProxy">Whether to connect through the proxy that the system names.</param>
    /// <param name="surroundings">What the client takes from the program around it.</param>
    internal Sender(string apiKey, bool usesProxy, LexqClient.Surroundings surroundings)
    {
        _apiKey = apiKey;
        _usesProxy = usesProxy;
        _surroundings = surroundings;
    }

    /// <summary>
    /// A connection, which one attempt at a time uses. A handler has no way to close just one of its
    /// connections, so each has a handler of its own. That handler opens a new one when LexQ has closed
    /// the last.
    /// </summary>
    private sealed class Connection : IDisposable
    {
        private readonly Sender _sender;
        private readonly HttpMessageInvoker _http;
        private readonly Lock _lock = new();
        private Socket? _socket;
        private Wire? _wire;
        private long _opened;
        private bool _disposed;

        internal Connection(Sender sender)
        {
            _sender = sender;
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                UseProxy = sender._usesProxy,
                // Adds no traceparent header, which would tell LexQ of the traces of the caller's own service.
                ActivityHeadersPropagator = null,
                ConnectCallback = OpenAsync,
                MeterFactory = NoMetrics.Instance,
                PooledConnectionIdleTimeout = LongestUnused,
                // The rest of an answer that is too large to read is not worth waiting for.
                MaxResponseDrainSize = 0,
                MaxResponseHeadersLength = MostHeaderKilobytes,
            };
            _http = new HttpMessageInvoker(sender._surroundings.Handler(handler), disposeHandler: true);
        }

        /// <summary>
        /// Which answer of the client was the last on this connection, counted from 1. It is 0 for a new
        /// one.
        /// </summary>
        internal long LastAnswer { get; set; }

        /// <summary>Whether the next request can go out on it.</summary>
        internal bool IsOpen
        {
            get
            {
                try
                {
                    // LexQ sends nothing between two answers, so a connection with something to read has
                    // closed or holds an answer that no request asked for.
                    return _socket is { } socket
                        && !socket.Poll(0, SelectMode.SelectRead)
                        && _wire is { IsInRecord: false }
                        && _sender._surroundings.Clock.GetElapsedTime(_opened) < Lifetime;
                }
                catch (Exception error) when (error is ObjectDisposedException or SocketException)
                {
                    // The handler closed it, as it does after an answer that says to.
                    return false;
                }
            }
        }

        internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _http.SendAsync(request, cancellationToken);

        private async ValueTask<Stream> OpenAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                lock (_lock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _socket = socket;
                    _opened = _sender._surroundings.Clock.GetTimestamp();
                }
                LastAnswer = 0;
                IPAddress[] addresses = await _sender.LookUpAsync(context.DnsEndPoint.Host).WaitAsync(cancellationToken).ConfigureAwait(false);
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return _wire = new Wire(socket);
            }
            catch (SocketException error) when (context.InitialRequestMessage is not Request)
            {
                // The handler connects to a proxy for a request of its own. This lets the message of the
                // call's error say that it was the proxy.
                socket.Dispose();
                throw new HttpRequestException(HttpRequestError.ProxyTunnelError, inner: error);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Closes the connection, even while it opens. The handler by itself would go on opening it for
        /// five more seconds.
        /// </summary>
        public void Dispose()
        {
            _http.Dispose();
            Socket? socket;
            lock (_lock)
            {
                _disposed = true;
                socket = _socket;
            }
            socket?.Dispose();
        }
    }

    /// <summary>
    /// The stream of a connection. It follows the TLS records that the handler reads, because the handler
    /// says nothing of a record before the whole of it is there.
    /// </summary>
    private sealed class Wire(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        // The handler reads in a loop, which gives its thread back to the pool only when a read has to wait.
        // No read has to while a server sends faster than the client can take it in. A few such connections
        // could hold every thread, and none would be left to end the calls at their deadlines.
        private const int MostWithoutWaiting = 8;

        // What is there of the header of a record, and how many bytes behind the header are to come.
        private readonly byte[] _header = new byte[5];
        private volatile int _headerLength, _left;
        private int _withoutWaiting;

        /// <summary>Whether a part of a record is there, and the rest of it is not.</summary>
        internal bool IsInRecord => _headerLength > 0 || _left > 0;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ValueTask<int> reading = base.ReadAsync(buffer, cancellationToken);
            _withoutWaiting = reading.IsCompleted ? _withoutWaiting + 1 : 0;
            int read = await reading.ConfigureAwait(false);
            Follow(buffer.Span[..read]);
            // A read with an empty buffer only asks whether there is something to read, and brings nothing.
            if (_withoutWaiting >= MostWithoutWaiting && read > 0)
            {
                _withoutWaiting = 0;
                // The rest goes on behind the work that waits for a thread now.
                await Task.Factory.StartNew(static () => { }, CancellationToken.None, TaskCreationOptions.PreferFairness, TaskScheduler.Default).ConfigureAwait(false);
            }
            return read;
        }

        private void Follow(ReadOnlySpan<byte> read)
        {
            while (!read.IsEmpty)
            {
                if (_left > 0)
                {
                    int part = Math.Min(_left, read.Length);
                    _left -= part;
                    read = read[part..];
                    continue;
                }
                // A record starts with a byte from 20 to 23. The answer of a proxy to a CONNECT request,
                // which comes in front of the first record, is text and has none of these.
                if (_headerLength == 0 && read[0] is < 20 or > 23)
                {
                    return;
                }
                _header[_headerLength++] = read[0];
                read = read[1..];
                if (_headerLength == _header.Length)
                {
                    // The last two bytes hold the length of the rest of the record.
                    _left = BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(3));
                    _headerLength = 0;
                }
            }
        }
    }

    /// <summary>
    /// Keeps the handlers out of .NET's HTTP metrics. For each handler, .NET 11 adds counters to them
    /// that stay until the process ends, and this client makes a handler for each connection.
    /// </summary>
    private sealed class NoMetrics : IMeterFactory
    {
        internal static readonly NoMetrics Instance = new();

        private readonly Meter _disposed = new("System.Net.Http");

        private NoMetrics() => _disposed.Dispose();

        public Meter Create(MeterOptions options) => _disposed;

        public void Dispose()
        {
        }
    }

    /// <summary>The request of an attempt.</summary>
    private sealed class Request(Uri target) : HttpRequestMessage(HttpMethod.Post, target)
    {
        // Without the headers, one of which is the API key: .NET writes this text to a program that
        // listens to the events of its HTTP code.
        public override string ToString() => $"{Method} {RequestUri}";
    }

    /// <summary>The body of a request.</summary>
    private sealed class Body : HttpContent
    {
        private readonly ReadOnlyMemory<byte> _bytes;

        internal Body(ReadOnlyMemory<byte> bytes)
        {
            _bytes = bytes;
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        /// <summary>
        /// Whether the handler asked for the bytes, which it does as soon as it has an open connection.
        /// </summary>
        internal bool WasAskedFor { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            WasAskedFor = true;
            try
            {
                await stream.WriteAsync(_bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // A server can answer before it has read the whole body, as with a 413 for one that is too
                // large, and close the connection. The answer can still be read, and without one the read
                // fails as this write did.
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }

    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, typeof(LexqClient));

    /// <summary>
    /// Closes the connections that no attempt is using. The attempts that go on close theirs when they
    /// end.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        CloseUnused(long.MaxValue);
    }

    /// <summary>Makes one attempt and reads the whole answer.</summary>
    /// <param name="target">Where the request goes.</param>
    /// <param name="idempotencyKey">The key of the call.</param>
    /// <param name="body">The request body.</param>
    /// <param name="fresh">Whether to open a connection for this attempt.</param>
    /// <param name="timeout">How long the attempt can take.</param>
    /// <param name="cancellationToken">The caller's token, which ends the attempt too.</param>
    internal async Task<Exchange> SendAsync(Uri target, string idempotencyKey, ReadOnlyMemory<byte> body, bool fresh, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var attempt = new CancellationTokenSource(timeout, _surroundings.Clock);
        using CancellationTokenRegistration canceling = cancellationToken.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), attempt);
        var content = new Body(body);
        using var request = new Request(target)
        {
            // Over HTTP/1.1, a connection serves one attempt at a time. Over HTTP/2, all calls of a client
            // would share one, and once a network device dropped it, every one of them would wait on it.
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = content,
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        request.Headers.TryAddWithoutValidation("User-Agent", s_userAgent);
        request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);

        Connection connection = Take(fresh, out long answers);
        Exchange exchange = await ExchangeAsync(connection, request, attempt.Token).ConfigureAwait(false);
        exchange = exchange with { HadConnection = content.WasAskedFor };
        if (exchange.Answer is not null)
        {
            Keep(connection);
            return exchange;
        }
        connection.Dispose();
        // What broke a connection that the client had kept, such as a network device that dropped it,
        // may have broken every one that was unused when the attempt began. Those that brought an answer
        // since then most likely work. A canceled attempt says nothing about its connection.
        if (exchange.HadConnection && connection.LastAnswer > 0 && !cancellationToken.IsCancellationRequested)
        {
            CloseUnused(answers);
        }
        return exchange;
    }

    private static async Task<Exchange> ExchangeAsync(Connection connection, Request request, CancellationToken attempt)
    {
        try
        {
            using HttpResponseMessage response = await connection.SendAsync(request, attempt).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.SwitchingProtocols)
            {
                // The client asks for no other protocol.
                return new Exchange(null, Problem: "101 Switching Protocols");
            }
            string? retryAfter = response.Headers.NonValidated.TryGetValues("Retry-After", out HeaderStringValues values) ? values.First() : null;
            ReadOnlyMemory<byte>? whole = await ReadAsync(response.Content, attempt).ConfigureAwait(false);
            return new Exchange(new Answer((int)response.StatusCode, retryAfter, whole));
        }
        catch (Exception error)
        {
            return attempt.IsCancellationRequested ? new Exchange(null, TimedOut: true) : new Exchange(null, Problem: NameOf(error));
        }
    }

    // Returns the unused connection that brought an answer last, or a new one, and how many answers the
    // client has had.
    private Connection Take(bool fresh, out long answers)
    {
        while (true)
        {
            Connection? last = null;
            lock (_lock)
            {
                answers = _answers;
                if (!fresh && _unused.Count > 0)
                {
                    last = _unused[^1];
                    _unused.RemoveAt(_unused.Count - 1);
                }
            }
            if (last is null)
            {
                return new Connection(this);
            }
            // The handler of a closed one would open another, although one that the client keeps may work.
            if (last.IsOpen)
            {
                return last;
            }
            last.Dispose();
        }
    }

    // Keeps a connection that brought an answer, unless the client keeps enough of them.
    private void Keep(Connection connection)
    {
        lock (_lock)
        {
            connection.LastAnswer = ++_answers;
            if (_unused.Count < MostKept && !_disposed)
            {
                _unused.Add(connection);
                return;
            }
        }
        connection.Dispose();
    }

    // Closes the unused connections that brought no answer after this many of the client's.
    private void CloseUnused(long answers)
    {
        List<Connection> closing;
        lock (_lock)
        {
            int others = _unused.FindIndex(connection => connection.LastAnswer > answers);
            closing = _unused.GetRange(0, others < 0 ? _unused.Count : others);
            _unused.RemoveRange(0, closing.Count);
        }
        closing.ForEach(connection => connection.Dispose());
    }

    // Returns the addresses of a host. Connections that open at the same time share one lookup. On
    // Linux and macOS, .NET makes the lookups of one host one after another, so while no name server
    // answers, a second one would begin only once the first had failed.
    private Task<IPAddress[]> LookUpAsync(string host)
    {
        lock (_lock)
        {
            if (_lookup is { Addresses.IsCompleted: false } last && last.Host == host)
            {
                return last.Addresses;
            }
            Task<IPAddress[]> addresses = _surroundings.LookUp(host);
            _lookup = (host, addresses);
            // When every attempt that waited for it is over, nothing else looks at how it failed.
            _ = addresses.ContinueWith(static failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return addresses;
        }
    }

    // Returns the body, or null when it is larger than the client reads.
    private static async Task<ReadOnlyMemory<byte>?> ReadAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > Contract.MaxResponseBytes)
        {
            return null;
        }
        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            // The buffer grows with what arrives, not with the length that the answer declares. One byte
            // more than that length leaves room to read the end.
            const int First = 16 * 1024;
            byte[] buffer = new byte[Math.Min(content.Headers.ContentLength + 1 ?? First, First)];
            int length = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return buffer.AsMemory(0, length);
                }
                length += read;
                if (length > Contract.MaxResponseBytes)
                {
                    return null;
                }
                if (length == buffer.Length)
                {
                    Array.Resize(ref buffer, Math.Min(2 * length, Contract.MaxResponseBytes + 1));
                }
            }
        }
    }

    // Names what kept an attempt from getting a whole answer, by the names .NET gives the kinds of
    // failure. It never uses the message of an exception, because one can quote what LexQ sent.
    private static string NameOf(Exception error)
    {
        string name = error.GetType().Name;
        for (Exception? each = error; each is not null; each = each.InnerException)
        {
            switch (each)
            {
                case SocketException socket:
                    return socket.SocketErrorCode.ToString();
                case HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError, InnerException: SocketException socket }:
                    return $"the connection to the proxy failed: {socket.SocketErrorCode}";
                case HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError, StatusCode: { } status }:
                    return $"the proxy answered {(int)status}";
                case HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } http:
                    name = http.HttpRequestError.ToString();
                    break;
                case HttpIOException { HttpRequestError: not HttpRequestError.Unknown } http:
                    name = http.HttpRequestError.ToString();
                    break;
                default:
                    break;
            }
        }
        return name;
    }
}
