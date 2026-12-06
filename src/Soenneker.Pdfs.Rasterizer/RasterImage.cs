using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.IO.Compression;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>An opaque, top-down RGB image with three bytes per pixel.</summary>
public sealed class RasterImage
{
    internal byte[] Buffer { get; }
    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<byte> Pixels => Buffer;

    internal RasterImage(int width, int height)
    {
        if (width < 1 || height < 1 || (long)width * height > 16_777_216)
            throw new InvalidDataException("Page must contain between 1 and 16,777,216 pixels.");
        Width = width;
        Height = height;
        Buffer = GC.AllocateUninitializedArray<byte>(checked(width * height * 3));
        Array.Fill(Buffer, (byte)255);
    }

    internal RasterImage Downsample(int factor, System.Threading.CancellationToken cancellation)
    {
        var result = new RasterImage((Width + factor - 1) / factor, (Height + factor - 1) / factor);
        int count = factor * factor;
        for (int y = 0; y < result.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < result.Width; x++)
            {
                int right = Math.Min((x + 1) * factor, Width), bottom = Math.Min((y + 1) * factor, Height);
                int white = 255 * (count - (right - x * factor) * (bottom - y * factor));
                int r = white, g = white, b = white;
                for (int row = y * factor; row < bottom; row++)
                {
                    int i = (row * Width + x * factor) * 3;
                    for (int col = x * factor; col < right; col++, i += 3)
                    {
                        r += Buffer[i]; g += Buffer[i + 1]; b += Buffer[i + 2];
                    }
                }
                int pixel = (y * result.Width + x) * 3;
                result.Buffer[pixel] = (byte)((r + count / 2) / count);
                result.Buffer[pixel + 1] = (byte)((g + count / 2) / count);
                result.Buffer[pixel + 2] = (byte)((b + count / 2) / count);
            }
        }
        return result;
    }

    /// <summary>Writes a lossless 8-bit RGB PNG and leaves the destination open.</summary>
    public void WritePng(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        foreach (var packet in EncodePng(default))
            destination.Write(packet.Span);
    }

    /// <summary>Writes a lossless RGB PNG in bounded chunks and leaves the destination open.</summary>
    /// <remarks>Cancellation or an output error can leave a partial PNG in the destination.</remarks>
    public async Task WritePngAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        foreach (var packet in EncodePng(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await destination.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        }
    }

    private IEnumerable<ReadOnlyMemory<byte>> EncodePng(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const int chunkSize = 32768;
        using var packet = new MemoryStream();
        packet.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8;
        header[9] = 2;
        Chunk(packet, "IHDR"u8, header);
        yield return packet.GetBuffer().AsMemory(0, (int)packet.Length);

        using var compressed = new MemoryStream();
        using (var compressor = new ZLibStream(compressed, CompressionLevel.Fastest, true))
        {
            int stride = Width * 3;
            for (int y = 0; y < Height; y++)
            {
                compressor.WriteByte(0);
                for (int x = 0; x < stride; x += chunkSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    compressor.Write(Buffer.AsSpan(y * stride + x, Math.Min(chunkSize, stride - x)));
                    if (compressed.Length >= chunkSize)
                    {
                        foreach (var data in DataChunks()) yield return data;
                    }
                }
            }
        }
        foreach (var data in DataChunks()) yield return data;
        packet.SetLength(0);
        Chunk(packet, "IEND"u8, []);
        yield return packet.GetBuffer().AsMemory(0, (int)packet.Length);

        IEnumerable<ReadOnlyMemory<byte>> DataChunks()
        {
            int length = (int)compressed.Length;
            for (int offset = 0; offset < length; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                packet.SetLength(0);
                Chunk(packet, "IDAT"u8, compressed.GetBuffer().AsSpan(offset, Math.Min(chunkSize, length - offset)));
                yield return packet.GetBuffer().AsMemory(0, (int)packet.Length);
            }
            compressed.SetLength(0);
        }
    }

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        uint crc = UpdateCrc(UpdateCrc(uint.MaxValue, type), data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        output.Write(word);
    }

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
