using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace LexQ.Tests;

/// <summary>A whole request that a RawServer got, and the stream to answer it on.</summary>
/// <param name="Connection">The number of its connection, counted from 1.</param>
/// <param name="Head">The request line and the headers.</param>
/// <param name="Body">The body.</param>
/// <param name="Stream">The connection.</param>
/// <param name="Wire">The connection under TLS, or the same one without TLS.</param>
internal sealed record RawRequest(int Connection, string Head, string Body, Stream Stream, RawServer.Holding Wire)
{
    internal string Path => Head.Split(' ')[1];

    internal string? Header(string name) => Head.Split("\r\n").Skip(1)
        .FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.OrdinalIgnoreCase))?[(name.Length + 2)..];

    /// <summary>Writes the bytes of the text, and says that the connection stays open.</summary>
    internal async Task<bool> AnswerAsync(string text)
    {
        await Stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        return true;
    }

    /// <summary>Returns once the client closes the connection.</summary>
    internal Task WaitForCloseAsync() => RawServer.WaitForCloseAsync(Stream);
}

/// <summary>
/// A server on this machine that reads each request whole and lets a test write the bytes of the
/// answer. The test returns false to close the connection.
/// </summary>
internal sealed class RawServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _over = new();
    private readonly Func<RawRequest, Task<bool>> _answer;
    // Those of the clients. The server holds them, so that the garbage collector does not close a
    // connection that a client left open.
    private readonly ConcurrentBag<SocketsHttpHandler> _handlers = [];
    private int _connections, _open;

    internal RawServer(Func<RawRequest, Task<bool>> answer)
    {
        _answer = answer;
        _listener.Start(512);
        _ = AcceptAsync();
    }

    /// <summary>A connection that can keep back what is written to it.</summary>
    internal sealed class Holding(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        /// <summary>What it keeps back, or null while it lets everything through.</summary>
        internal List<byte>? Held { get; set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Held is null)
            {
                return base.WriteAsync(buffer, cancellationToken);
            }
            Held.AddRange(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The certificate to speak TLS with, or null for plain http.</summary>
    internal X509Certificate2? Certificate { get; init; }

    /// <summary>What times the calls of the clients.</summary>
    internal LeapClock Clock { get; init; } = new();

    /// <summary>What the first connection gets instead of a TLS handshake.</summary>
    internal Func<Stream, Task>? First { get; init; }

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal string Url => string.Create(CultureInfo.InvariantCulture, $"{(Certificate is null ? "http" : "https")}://127.0.0.1:{Port}");

    /// <summary>How many connections the server accepted.</summary>
    internal int Connections => Volatile.Read(ref _connections);

    /// <summary>Returns once that many of them are open.</summary>
    internal async Task HasOpenAsync(int count)
    {
        var clock = Stopwatch.StartNew();
        while (Volatile.Read(ref _open) != count)
        {
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }

    internal ConcurrentQueue<RawRequest> Requests { get; } = [];

    /// <summary>Returns an answer with a declared length.</summary>
    internal static string Http(int status, string body, params string[] headers) =>
        $"HTTP/1.1 {status} Status\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{string.Concat(headers.Select(header => header + "\r\n"))}\r\n{body}";

    /// <summary>Reads what else comes on a connection, and returns once the client closes it.</summary>
    internal static async Task WaitForCloseAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null);
        }
        catch (IOException)
        {
            // It closed the connection while bytes of the answer were still on their way.
        }
    }

    /// <summary>Runs an action on each request before the handler of its connection gets it.</summary>
    private sealed class Before(HttpMessageHandler handler, Func<HttpRequestMessage, CancellationToken, Task> action) : DelegatingHandler(handler)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await action(request, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Returns a client that calls this server.</summary>
    /// <param name="options">The options of the client.</param>
    /// <param name="change">Changes the handler of each connection.</param>
    /// <param name="lookUp">Returns the addresses of a host.</param>
    /// <param name="before">What to do once the client has picked the connection for a request.</param>
    internal LexqClient Connect(LexqClientOptions? options = null, Action<SocketsHttpHandler>? change = null, Func<string, Task<IPAddress[]>>? lookUp = null, Func<HttpRequestMessage, CancellationToken, Task>? before = null)
    {
        options ??= new();
        options.BaseUrl = Url;
        return new LexqClient(FakeLexq.ApiKey, options, new LexqClient.Surroundings
        {
            Clock = Clock,
            Handler = handler =>
            {
                _handlers.Add(handler);
                change?.Invoke(handler);
                return before is null ? handler : new Before(handler, before);
            },
            LookUp = lookUp ?? Dns.GetHostAddressesAsync,
        });
    }

    public void Dispose()
    {
        _over.Cancel();
        _listener.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                Socket socket = await _listener.AcceptSocketAsync(_over.Token);
                _ = ServeAsync(socket, Interlocked.Increment(ref _connections));
            }
        }
        catch (Exception) when (_over.IsCancellationRequested)
        {
            // The test is over.
        }
    }

    private async Task ServeAsync(Socket socket, int connection)
    {
        Interlocked.Increment(ref _open);
        try
        {
            using var plain = new Holding(socket);
            Stream stream = plain;
            if (connection == 1 && First is not null)
            {
                await First(stream);
                return;
            }
            if (Certificate is not null)
            {
                var tls = new SslStream(plain);
                // It speaks HTTP/1.1 only, so a client that took this offer of HTTP/2 would get no answer.
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate, ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11] }, _over.Token);
                stream = tls;
            }
            while (await ReadAsync(stream, plain, connection) is { } request)
            {
                Requests.Enqueue(request);
                if (!await _answer(request))
                {
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
        {
            // The client closed the connection, or the test is over.
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    // Returns the next request on a connection, or null when the client closes it.
    private async Task<RawRequest?> ReadAsync(Stream stream, Holding wire, int connection)
    {
        byte[] buffer = new byte[16 * 1024];
        int length = 0, bodyStart;
        while ((bodyStart = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) + 4) < 4)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), _over.Token);
            if (read == 0)
            {
                return null;
            }
            length += read;
        }
        string head = Encoding.Latin1.GetString(buffer, 0, bodyStart - 4);
        var request = new RawRequest(connection, head, "", stream, wire);
        byte[] body = new byte[int.Parse(request.Header("Content-Length") ?? "0", CultureInfo.InvariantCulture)];
        int arrived = length - bodyStart;
        buffer.AsSpan(bodyStart, arrived).CopyTo(body);
        await stream.ReadExactlyAsync(body.AsMemory(arrived), _over.Token);
        return request with { Body = Encoding.UTF8.GetString(body) };
    }
}
