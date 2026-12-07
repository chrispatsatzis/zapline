using System.IO.Compression;
using System.Net;
using Zapline.Core.Models;

namespace Zapline.Core.Sources;

/// <summary>Opens a playlist from a file or URL: counts raw bytes for progress and transparently un-gzips.</summary>
public static class SourceStreams
{
    public sealed record Opened(Stream Stream, long? Length, Func<long> BytesRead) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    public static Task<Opened> OpenFileAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            throw new SourceException(SyncErrorKind.Unreachable, $"File not found: {Path.GetFileName(path)}");
        }

        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SourceException(SyncErrorKind.Unreachable, $"Couldn't read {Path.GetFileName(path)}.", ex);
        }

        return WrapAsync(file, file.Length, ct);
    }

    public static async Task<Opened> OpenUrlAsync(HttpClient http, string url, string userAgent, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SourceException(SyncErrorKind.Timeout, "The provider took too long to answer.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, "Couldn't reach the provider.", ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            throw new SourceException(SyncErrorKind.InvalidFormat, "That isn't a valid playlist address.", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? new SourceException(SyncErrorKind.AuthFailed, $"The provider refused the request (HTTP {(int)status}).")
                : new SourceException(SyncErrorKind.Unreachable, $"The provider answered HTTP {(int)status}.");
        }

        Stream body;
        try
        {
            body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response.Dispose();
            throw Translate(ex) ?? ex;
        }

        return await WrapAsync(new ResponseOwningStream(body, response), response.Content.Headers.ContentLength, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads up to the first non-whitespace byte (skipping a UTF-8 BOM) and returns a stream that replays everything
    /// read, plus that byte (-1 at EOF). Lets callers reject HTML or non-JSON bodies before parsing.
    /// </summary>
    public static async Task<(Stream Stream, int FirstByte)> SniffAsync(Stream inner, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await inner.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            for (var i = filled; i < filled + n; i++)
            {
                var b = buffer[i];
                var isBom = i <= 2 && b is 0xEF or 0xBB or 0xBF;
                if (!isBom && b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                {
                    return (new PrefixedStream(buffer[..(filled + n)], inner), b);
                }
            }

            filled += n;
        }

        return (new PrefixedStream(buffer[..filled], inner), -1);
    }

    internal static async Task<Opened> WrapAsync(Stream raw, long? length, CancellationToken ct)
    {
        try
        {
            var counting = new CountingStream(raw);
            var head = new byte[2];
            var read = 0;
            while (read < 2)
            {
                var n = await counting.ReadAsync(head.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            Stream stream = new PrefixedStream(head.AsSpan(0, read).ToArray(), counting);
            var gzip = read == 2 && head[0] == 0x1F && head[1] == 0x8B;
            if (gzip)
            {
                stream = new GZipStream(stream, CompressionMode.Decompress);
            }

            return new Opened(new GuardedStream(stream, gzip ? counting : null), length, () => counting.BytesRead);
        }
        catch (Exception ex)
        {
            raw.Dispose();
            throw Translate(ex) ?? ex;
        }
    }

    /// <summary>Maps mid-stream I/O failures (reset connection, truncated gzip) to the sync error kinds.</summary>
    private static SourceException? Translate(Exception ex) => ex switch
    {
        SourceException se => se,
        InvalidDataException => new SourceException(SyncErrorKind.InvalidFormat, "The playlist is corrupt or cut short.", ex),
        IOException or HttpRequestException =>
            new SourceException(SyncErrorKind.Unreachable, "The connection dropped while reading the playlist.", ex),
        _ => null,
    };

    /// <summary>
    /// Translates mid-stream failures. GZipStream silently ends a truncated file, so for gzip the decompressed size is
    /// checked against the trailer's ISIZE (the last 4 raw bytes) at end of stream.
    /// </summary>
    private sealed class GuardedStream(Stream inner, CountingStream? gzipSource) : ReadOnlyStream
    {
        private long _total;
        private bool _verified;

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return Check(inner.Read(buffer, offset, count));
            }
            catch (Exception ex) when (Translate(ex) is { } se)
            {
                throw se;
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try
            {
                return Check(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (Translate(ex) is { } se)
            {
                throw se;
            }
        }

        private int Check(int n)
        {
            _total += n;
            if (n == 0 && gzipSource is not null && !_verified)
            {
                _verified = true;
                var tail = gzipSource.Tail;
                var isize = tail.Length >= 4 ? BitConverter.ToUInt32(tail[^4..]) : (uint?)null;
                if (isize != unchecked((uint)_total))
                {
                    throw new InvalidDataException("The gzip stream ended early.");
                }
            }

            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CountingStream(Stream inner) : ReadOnlyStream
    {
        private long _bytes;
        private byte[] _tail = [];

        public long BytesRead => Interlocked.Read(ref _bytes);

        /// <summary>The last (up to) 8 bytes read: a gzip trailer.</summary>
        public byte[] Tail => _tail;

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, count), buffer.AsSpan(offset));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct).ConfigureAwait(false), buffer.Span);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int Count(int n, ReadOnlySpan<byte> data)
        {
            Interlocked.Add(ref _bytes, n);
            if (n > 0)
            {
                _tail = [.. _tail.Concat(data[Math.Max(0, n - 8)..n].ToArray()).TakeLast(8)];
            }

            return n;
        }
    }

    /// <summary>Replays the sniffed bytes before the rest of the stream.</summary>
    internal sealed class PrefixedStream(byte[] prefix, Stream inner) : ReadOnlyStream
    {
        private int _offset;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < prefix.Length)
            {
                var n = Math.Min(count, prefix.Length - _offset);
                Array.Copy(prefix, _offset, buffer, offset, n);
                _offset += n;
                return n;
            }

            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_offset < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsSpan(_offset, n).CopyTo(buffer.Span);
                _offset += n;
                return ValueTask.FromResult(n);
            }

            return inner.ReadAsync(buffer, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    internal sealed class ResponseOwningStream(Stream inner, HttpResponseMessage response) : ReadOnlyStream
    {
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            inner.ReadAsync(buffer, ct);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    internal abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
