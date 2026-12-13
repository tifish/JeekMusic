using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace JeekMusic.Sync;

/// <summary>
/// Single-port HAProxy PROXY protocol v2 auto-detector.
/// Connections beginning with a PROXY v2 header have the client IP parsed regardless of source IP;
/// connections without a v2 header (such as direct TLS starting with 0x16) pass through untouched.
/// </summary>
internal static class ProxyProtocolV2
{
    internal static readonly byte[] Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];
    private const int MaxPayloadBytes = 536;

    internal static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// Only loopback or private/link-local reverse proxies (e.g. local frpc or LAN router) are trusted
    /// to supply a PROXY protocol v2 client address; direct public peers cannot spoof rate-limit IPs.
    /// </summary>
    internal static bool IsTrustedProxySource(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal) return true;
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 ULA
        }
        return false;
    }

    internal static async Task<(IPAddress ClientIp, bool IsProxied, Stream Stream)> UnwrapAsync(
        Stream stream,
        IPAddress rawRemote,
        CancellationToken cancel,
        Func<IPAddress, bool>? allowProxy = null)
    {
        var normalized = Normalize(rawRemote);
        if (!(allowProxy ?? IsTrustedProxySource)(normalized))
            return (normalized, false, stream);

        var first = new byte[1];
        var read = await stream.ReadAsync(first, cancel).ConfigureAwait(false);
        if (read == 0) throw new EndOfStreamException();
        if (first[0] != Signature[0])
            return (normalized, false, new PrefixedStream(stream, first));

        var header = new byte[Signature.Length + 4];
        header[0] = first[0];
        var filled = 1;
        while (filled < Signature.Length)
        {
            var n = await stream.ReadAsync(header.AsMemory(filled, Signature.Length - filled), cancel).ConfigureAwait(false);
            if (n == 0) return (normalized, false, new PrefixedStream(stream, header[..filled]));
            filled += n;
            if (!header.AsSpan(0, filled).SequenceEqual(Signature.AsSpan(0, filled)))
                return (normalized, false, new PrefixedStream(stream, header[..filled]));
        }

        await stream.ReadExactlyAsync(header.AsMemory(Signature.Length, 4), cancel).ConfigureAwait(false);
        var verCmd = header[Signature.Length];
        var famProto = header[Signature.Length + 1];
        var payloadLen = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(Signature.Length + 2, 2));
        if ((verCmd & 0xF0) != 0x20 || payloadLen > MaxPayloadBytes)
            throw new IOException("Invalid PROXY protocol v2 header");

        var cmd = verCmd & 0x0F;
        if (cmd is not (0x00 or 0x01))
            throw new IOException("Unsupported PROXY protocol v2 command");

        var payload = payloadLen > 0 ? new byte[payloadLen] : [];
        if (payloadLen > 0)
            await stream.ReadExactlyAsync(payload, cancel).ConfigureAwait(false);

        if (cmd == 0x00) // LOCAL (health check / proxy itself)
            return (normalized, true, stream);

        var family = famProto & 0xF0;
        if (family == 0x10) // AF_INET
        {
            if (payloadLen < 12) throw new IOException("Truncated PROXY v2 IPv4 address");
            return (new IPAddress(payload.AsSpan(0, 4)), true, stream);
        }
        if (family == 0x20) // AF_INET6
        {
            if (payloadLen < 36) throw new IOException("Truncated PROXY v2 IPv6 address");
            return (Normalize(new IPAddress(payload.AsSpan(0, 16))), true, stream);
        }

        return (normalized, true, stream);
    }

    internal static byte[] BuildHeader(IPAddress sourceIp, ushort sourcePort, IPAddress destIp, ushort destPort)
    {
        sourceIp = Normalize(sourceIp);
        destIp = Normalize(destIp);
        if (sourceIp.AddressFamily == AddressFamily.InterNetwork && destIp.AddressFamily == AddressFamily.InterNetwork)
        {
            var buf = new byte[Signature.Length + 4 + 12];
            Signature.CopyTo(buf, 0);
            buf[12] = 0x21; // v2 PROXY
            buf[13] = 0x11; // AF_INET + STREAM
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 12);
            sourceIp.TryWriteBytes(buf.AsSpan(16, 4), out _);
            destIp.TryWriteBytes(buf.AsSpan(20, 4), out _);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), destPort);
            return buf;
        }
        else
        {
            var src6 = sourceIp.AddressFamily == AddressFamily.InterNetworkV6 ? sourceIp : sourceIp.MapToIPv6();
            var dst6 = destIp.AddressFamily == AddressFamily.InterNetworkV6 ? destIp : destIp.MapToIPv6();
            var buf = new byte[Signature.Length + 4 + 36];
            Signature.CopyTo(buf, 0);
            buf[12] = 0x21; // v2 PROXY
            buf[13] = 0x21; // AF_INET6 + STREAM
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 36);
            src6.TryWriteBytes(buf.AsSpan(16, 16), out _);
            dst6.TryWriteBytes(buf.AsSpan(32, 16), out _);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), sourcePort);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(50, 2), destPort);
            return buf;
        }
    }

    private sealed class PrefixedStream(Stream inner, byte[] prefix) : Stream
    {
        private int _offset;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_offset < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsSpan(_offset, n).CopyTo(buffer);
                _offset += n;
                return n;
            }
            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var n = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsSpan(_offset, n).CopyTo(buffer.Span);
                _offset += n;
                return ValueTask.FromResult(n);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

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
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
