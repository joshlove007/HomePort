using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// The browser's side of a WebSocket the gate passes on. YARP copies its bytes without reading them, so this follows where
/// each message frame from the app ends: only there can the gate put a close frame of its own (RFC 6455 §5) without
/// garbling the app's. After that nothing more from the app goes out, while the browser's answer still goes in.
/// </summary>
internal sealed class GateSocketStream(Stream inner) : Stream
{
    private const int CloseOpcode = 8;

    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly byte[] _header = new byte[14];
    private int _headerLength;
    private ulong _payloadLeft;
    private bool _inCloseFrame;
    private bool _ended;
    private byte[]? _close;

    private bool BetweenFrames => _headerLength == 0 && _payloadLeft == 0;

    /// <summary>Hands <paramref name="opened"/> the stream once this request becomes a WebSocket (HTTP/1.1 or HTTP/2); other requests are left alone.</summary>
    public static void Follow(HttpContext http, Action<GateSocketStream> opened)
    {
        GateSocketStream Wrap(Stream stream)
        {
            var socket = new GateSocketStream(stream);
            opened(socket);
            return socket;
        }

        var features = http.Features;
        if (features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true } upgrade &&
            string.Equals(http.Request.Headers.Upgrade.ToString(), "websocket", StringComparison.OrdinalIgnoreCase))
        {
            features.Set<IHttpUpgradeFeature>(new Upgrade(upgrade, Wrap));
        }

        if (features.Get<IHttpExtendedConnectFeature>() is { IsExtendedConnect: true } connect &&
            string.Equals(connect.Protocol, "websocket", StringComparison.OrdinalIgnoreCase))
        {
            features.Set<IHttpExtendedConnectFeature>(new ExtendedConnect(connect, Wrap));
        }
    }

    /// <summary>Tells the browser the WebSocket is closed: now, or as soon as the frame the app is sending is through.</summary>
    public async Task CloseAsync(WebSocketCloseStatus code, string reason, CancellationToken cancellationToken)
    {
        // Always short: a control frame holds at most 125 bytes, two of them the code.
        var text = Encoding.UTF8.GetBytes(reason);
        var frame = new byte[4 + text.Length];
        (frame[0], frame[1]) = (0x80 | CloseOpcode, (byte)(2 + text.Length));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)code);
        text.CopyTo(frame, 4);

        await _writing.WaitAsync(cancellationToken);
        try
        {
            _close = frame;
            if (BetweenFrames)
            {
                await EndAsync(cancellationToken);
            }
        }
        finally
        {
            _writing.Release();
        }
    }

    // Nothing after a close frame, whoever sent it.
    private async ValueTask EndAsync(CancellationToken cancellationToken)
    {
        if (!_ended)
        {
            _ended = true;
            await inner.WriteAsync(_close, cancellationToken);
            await inner.FlushAsync(cancellationToken);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _writing.WaitAsync(cancellationToken);
        try
        {
            if (_ended)
            {
                return;
            }

            var send = _close is not null && BetweenFrames ? 0 : Advance(buffer.Span, stopAfterFrame: _close is not null);
            if (send > 0)
            {
                await inner.WriteAsync(buffer[..send], cancellationToken);
            }

            if (_close is not null && BetweenFrames)
            {
                await EndAsync(cancellationToken);
            }
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Follows the frames in <paramref name="data"/>; returns how much of it to send: all, or up to the end of a frame that is the last.</summary>
    private int Advance(ReadOnlySpan<byte> data, bool stopAfterFrame)
    {
        var position = 0;
        while (position < data.Length)
        {
            if (_payloadLeft > 0)
            {
                var part = (int)Math.Min((ulong)(data.Length - position), _payloadLeft);
                position += part;
                _payloadLeft -= (ulong)part;
            }
            else
            {
                _header[_headerLength++] = data[position++];
                if (_headerLength < 2 || _headerLength < HeaderSize())
                {
                    continue;
                }

                _payloadLeft = (_header[1] & 0x7f) switch
                {
                    126 => BinaryPrimitives.ReadUInt16BigEndian(_header.AsSpan(2)),
                    127 => BinaryPrimitives.ReadUInt64BigEndian(_header.AsSpan(2)),
                    var length => (ulong)length,
                };
                _inCloseFrame = (_header[0] & 0x0f) == CloseOpcode;
                _headerLength = 0;
            }

            if (BetweenFrames)
            {
                _ended |= _inCloseFrame;
                if (stopAfterFrame || _ended)
                {
                    return position;
                }
            }
        }

        return position;
    }

    private int HeaderSize() => 2 + (_header[1] & 0x7f) switch { 126 => 2, 127 => 8, _ => 0 } + ((_header[1] & 0x80) != 0 ? 4 : 0);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        // The gate may be writing its close frame, and the two mustn't overlap.
        await _writing.WaitAsync(cancellationToken);
        try
        {
            await inner.FlushAsync(cancellationToken);
        }
        finally
        {
            _writing.Release();
        }
    }

    public override bool CanRead => inner.CanRead;

    public override bool CanWrite => inner.CanWrite;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed class Upgrade(IHttpUpgradeFeature inner, Func<Stream, Stream> wrap) : IHttpUpgradeFeature
    {
        public bool IsUpgradableRequest => inner.IsUpgradableRequest;

        public async Task<Stream> UpgradeAsync() => wrap(await inner.UpgradeAsync());
    }

    private sealed class ExtendedConnect(IHttpExtendedConnectFeature inner, Func<Stream, Stream> wrap) : IHttpExtendedConnectFeature
    {
        public bool IsExtendedConnect => inner.IsExtendedConnect;

        public string? Protocol => inner.Protocol;

        public async ValueTask<Stream> AcceptAsync() => wrap(await inner.AcceptAsync());
    }
}
