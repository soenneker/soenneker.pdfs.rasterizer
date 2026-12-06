using System;
using System.Buffers.Binary;
using System.IO;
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
        Buffer = new byte[checked(width * height * 3)];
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
        destination.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], Height);
        header[8] = 8;
        header[9] = 2;
        Chunk(destination, "IHDR"u8, header);
        using var bytes = new MemoryStream();
        using (var compressor = new ZLibStream(bytes, CompressionLevel.Fastest, true))
        {
            for (int y = 0; y < Height; y++)
            {
                compressor.WriteByte(0);
                compressor.Write(Buffer.AsSpan(y * Width * 3, Width * 3));
            }
        }
        Chunk(destination, "IDAT"u8, bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
        Chunk(destination, "IEND"u8, []);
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

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
        }
        return crc;
    }
}
