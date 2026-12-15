using System.Globalization;
using System.Text;

namespace AcerToolkit.Lib.Ipc;

/// <summary>
/// The service's end of a client's pipe. Everything passes through as it is, but the bytes read are followed through the
/// header-delimited framing StreamJsonRpc reads (<c>Content-Length: N</c>, a blank line, then N bytes), and a message
/// announced as larger than the limit, or a header that never ends, fails the read with
/// <see cref="InvalidDataException"/>: the connection closes before the handler buffers it.
/// </summary>
public sealed class MessageSizeLimitStream(Stream inner, long maxMessageBytes) : Stream
{
    /// <summary>The most a message's headers may take, blank line included. StreamJsonRpc writes about 60 bytes.</summary>
    public const int MaxHeaderBytes = 4096;

    private static ReadOnlySpan<byte> HeaderEnd => "\r\n\r\n"u8;

    private readonly byte[] _header = new byte[MaxHeaderBytes];
    private int _headerLength;
    private long _bodyLeft;

    public long MaxMessageBytes { get; } = maxMessageBytes;

    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Follow(buffer[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Follow(buffer.Span[..read]);
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Moves through the framing over <paramref name="data"/>, the bytes just read.</summary>
    /// <exception cref="InvalidDataException">A message over the limit, or headers that are too long or have no length.</exception>
    private void Follow(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_bodyLeft > 0)
            {
                var body = (int)Math.Min(_bodyLeft, data.Length);
                _bodyLeft -= body;
                data = data[body..];
                continue;
            }
            if (_headerLength == MaxHeaderBytes)
                throw new InvalidDataException($"A message's headers are longer than {MaxHeaderBytes} bytes.");
            _header[_headerLength++] = data[0];
            data = data[1..];
            if (_header.AsSpan(0, _headerLength).EndsWith(HeaderEnd))
            {
                _bodyLeft = ContentLength(_header.AsSpan(0, _headerLength));
                _headerLength = 0;
            }
        }
    }

    private long ContentLength(ReadOnlySpan<byte> header)
    {
        foreach (var line in Encoding.ASCII.GetString(header).Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!long.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                throw new InvalidDataException("A message's Content-Length isn't a number.");
            if (length > MaxMessageBytes)
                throw new InvalidDataException($"A message of {length} bytes is over the pipe's limit of {MaxMessageBytes} bytes.");
            return length;
        }
        throw new InvalidDataException("A message has no Content-Length.");
    }
}
