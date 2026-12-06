using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Pdfs.Rasterizer;

// Zlib writes directly into an IDAT packet. The rented buffer remains owned
// by this encoder until the destination has consumed the final packet.
internal sealed class PngChunkStream(Stream destination, bool asynchronous, CancellationToken cancellation) : Stream
{
    private const int PayloadSize = 32768 - 12;
    private readonly byte[] _packet = ArrayPool<byte>.Shared.Rent(PayloadSize + 12);
    private int _used;
    private bool _returned;
    internal bool Aborted { private get; set; }

    internal ValueTask WriteHeader(int width, int height)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        signature.CopyTo(_packet);
        var header = _packet.AsSpan(16, 13);
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 2;
        return SendChunk("IHDR"u8, 13, 8);
    }

    private ValueTask SendChunk(ReadOnlySpan<byte> type, int length, int offset = 0)
    {
        cancellation.ThrowIfCancellationRequested();
        var chunk = _packet.AsSpan(offset, length + 12);
        BinaryPrimitives.WriteInt32BigEndian(chunk, length);
        type.CopyTo(chunk[4..]);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[(8 + length)..], ~UpdateCrc(uint.MaxValue, chunk.Slice(4, length + 4)));
        int total = offset + chunk.Length;
        if (asynchronous) return destination.WriteAsync(_packet.AsMemory(0, total), cancellation);
        destination.Write(_packet.AsSpan(0, total));
        return ValueTask.CompletedTask;
    }

    private ValueTask SendData()
    {
        int length = _used;
        _used = 0;
        return SendChunk("IDAT"u8, length);
    }

    internal async ValueTask Finish()
    {
        if (_used > 0) await SendData().ConfigureAwait(false);
        await SendChunk("IEND"u8, 0).ConfigureAwait(false);
    }

    private int Append(ReadOnlySpan<byte> data)
    {
        int count = Math.Min(data.Length, PayloadSize - _used);
        data[..count].CopyTo(_packet.AsSpan(8 + _used));
        _used += count;
        return count;
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        if (Aborted) return;
        while (!data.IsEmpty)
        {
            data = data[Append(data)..];
            if (_used == PayloadSize) SendData().GetAwaiter().GetResult();
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (Aborted) return;
        while (!data.IsEmpty)
        {
            data = data[Append(data.Span)..];
            if (_used == PayloadSize) await SendData().ConfigureAwait(false);
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_returned)
        {
            _returned = true;
            ArrayPool<byte>.Shared.Return(_packet);
        }
        base.Dispose(disposing);
    }

    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override bool CanRead => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = crc;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc;
    }
}
