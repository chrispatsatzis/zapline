using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Zapline.Player.Tests;

/// <summary>
/// Loopback HTTP server, one request per connection. Either every request gets a fixed status and no body, or a
/// route function maps the request to a 200 response (null means 404). A response can be cut short to simulate a
/// dropped connection. Every request is recorded in <see cref="Requests"/>.
/// </summary>
internal sealed class StaticHttpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<Request, Content?>? _route;
    private readonly byte[]? _fixedResponse;
    private readonly ConcurrentDictionary<string, int> _hitsPerPath = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Request> _requests = new();
    private int _connections;

    public StaticHttpServer(int status, string reason)
    {
        _fixedResponse = Head(status, reason, "text/plain", 0);
        Url = Listen();
    }

    public StaticHttpServer(Func<string, Content?> route)
        : this((Request request) => route(request.Path))
    {
    }

    public StaticHttpServer(Func<Request, Content?> route)
    {
        _route = route;
        Url = Listen();
    }

    /// <param name="TruncateAfter">
    /// If set, send the full headers (with the full Content-Length) but only this many body bytes, then close the
    /// connection: a mid-stream drop.
    /// </param>
    public sealed record Content(string ContentType, byte[] Body, int? TruncateAfter = null);

    /// <param name="Attempt">1 for the first request for <paramref name="Path"/>, 2 for the second, and so on.</param>
    public sealed record Request(string Path, string? UserAgent, int Attempt);

    /// <summary>Base URL ending in a slash.</summary>
    public string Url { get; }

    /// <summary>Accepted connections (one request each).</summary>
    public int RequestCount => Volatile.Read(ref _connections);

    /// <summary>Parsed requests, in arrival order.</summary>
    public IReadOnlyCollection<Request> Requests => _requests;

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }

    private static byte[] Head(int status, string reason, string contentType, int length) =>
        Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n");

    private string Listen()
    {
        _listener.Start();
        _ = Task.Run(ServeAsync);
        return $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var length = 0;
                while (length < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(length), _cts.Token);
                    length += read;
                    if (read == 0 || Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                var request = Parse(Encoding.ASCII.GetString(buffer, 0, length));
                _requests.Enqueue(request);
                await stream.WriteAsync(Respond(request), _cts.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
                // The client hung up early or the server is shutting down; nothing to do.
            }
        }
    }

    private Request Parse(string head)
    {
        var lines = head.Split("\r\n");

        // Request line: "GET /path HTTP/1.1".
        var requestLine = lines[0].Split(' ');
        var path = requestLine.Length > 1 ? requestLine[1] : "/";
        string? userAgent = null;
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
            {
                userAgent = line["User-Agent:".Length..].Trim();
            }
        }

        return new Request(path, userAgent, _hitsPerPath.AddOrUpdate(path, 1, (_, hits) => hits + 1));
    }

    private byte[] Respond(Request request)
    {
        if (_fixedResponse is not null)
        {
            return _fixedResponse;
        }

        if (_route!(request) is not { } content)
        {
            return Head(404, "Not Found", "text/plain", 0);
        }

        var body = content.TruncateAfter is { } cut ? content.Body.AsSpan(0, Math.Min(cut, content.Body.Length)) : content.Body;
        return [.. Head(200, "OK", content.ContentType, content.Body.Length), .. body];
    }
}
