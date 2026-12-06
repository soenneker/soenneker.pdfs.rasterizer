using System;
using System.Buffers;
using System.Runtime.Intrinsics;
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

    internal RasterImage(int width, int height, bool whiteBackground = true)
    {
        if (width < 1 || height < 1 || (long)width * height > 16_777_216)
            throw new InvalidDataException("Page must contain between 1 and 16,777,216 pixels.");
        Width = width;
        Height = height;
        Buffer = GC.AllocateUninitializedArray<byte>(checked(width * height * 3));
        if (whiteBackground) Array.Fill(Buffer, (byte)255);
    }

    internal RasterImage Downsample(int factor, System.Threading.CancellationToken cancellation)
    {
        var result = new RasterImage((Width + factor - 1) / factor, (Height + factor - 1) / factor, whiteBackground: false);
        int count = factor * factor;
        for (int y = 0; y < result.Height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            int firstColumn = factor == 2 && y * 2 + 1 < Height ? DownsamplePairs(result, y) : 0;
            for (int x = firstColumn; x < result.Width; x++)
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

    private int DownsamplePairs(RasterImage result, int y)
    {
        int stride = Width * 3;
        int source = y * 2 * stride;
        int dest = y * result.Width * 3;
        int pairs = Width / 2;
        int x = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            // Each six input bytes contain two RGB pixels. Sum the four
            // samples, then retain RGB triplets starting at bytes 0, 6 and 12.
            var select = Vector128.Create((byte)0, 1, 2, 6, 7, 8, 12, 13, 14, 0, 0, 0, 0, 0, 0, 0);
            for (; x + 6 <= pairs; x += 3, source += 18, dest += 9)
            {
                var upper = Vector128.LoadUnsafe(ref Buffer[source]);
                var upperNext = Vector128.LoadUnsafe(ref Buffer[source + 3]);
                var lower = Vector128.LoadUnsafe(ref Buffer[source + stride]);
                var lowerNext = Vector128.LoadUnsafe(ref Buffer[source + stride + 3]);
                var low = Vector128.WidenLower(upper) + Vector128.WidenLower(upperNext) +
                          Vector128.WidenLower(lower) + Vector128.WidenLower(lowerNext);
                var high = Vector128.WidenUpper(upper) + Vector128.WidenUpper(upperNext) +
                           Vector128.WidenUpper(lower) + Vector128.WidenUpper(lowerNext);
                var rounding = Vector128.Create((ushort)2);
                var average = Vector128.Narrow((low + rounding) >> 2, (high + rounding) >> 2);
                Vector128.Shuffle(average, select).StoreUnsafe(ref result.Buffer[dest]);
            }
        }
        for (; x < pairs; x++, source += 6, dest += 3)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                int i = source + channel;
                result.Buffer[dest + channel] = (byte)((Buffer[i] + Buffer[i + 3] +
                    Buffer[i + stride] + Buffer[i + stride + 3] + 2) >> 2);
            }
        }
        return pairs;
    }

    /// <summary>Writes a lossless 8-bit RGB PNG and leaves the destination open.</summary>
    public void WritePng(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        WritePngCore(destination, false, default).GetAwaiter().GetResult();
    }

    /// <summary>Writes a lossless RGB PNG in bounded chunks and leaves the destination open.</summary>
    /// <remarks>Cancellation or an output error can leave a partial PNG in the destination.</remarks>
    public async Task WritePngAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await WritePngCore(destination, true, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask WritePngCore(Stream destination, bool asynchronous, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Include each row's filter byte in the same compressor input as its pixels.
        const int batchSize = 32768;
        var batch = ArrayPool<byte>.Shared.Rent(batchSize);
        try
        {
            using var output = new PngChunkStream(destination, asynchronous, cancellation);
            await output.WriteHeader(Width, Height).ConfigureAwait(false);
            var compressor = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true);
            try
            {
                int stride = Width * 3, position = 0, rowOffset = -1;
                while (position < Buffer.Length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int used = 0;
                    while (used < batchSize && position < Buffer.Length)
                    {
                        if (rowOffset < 0)
                        {
                            batch[used++] = 0;
                            rowOffset = 0;
                        }
                        int count = Math.Min(stride - rowOffset, batchSize - used);
                        Buffer.AsSpan(position, count).CopyTo(batch.AsSpan(used));
                        position += count;
                        used += count;
                        rowOffset += count;
                        if (rowOffset == stride) rowOffset = -1;
                    }
                    if (asynchronous) await compressor.WriteAsync(batch.AsMemory(0, used), cancellation).ConfigureAwait(false);
                    else compressor.Write(batch.AsSpan(0, used));
                }
            }
            catch
            {
                // Disposing zlib can produce more data after a failed write.
                output.Aborted = true;
                throw;
            }
            finally
            {
                // Zlib emits its trailer during disposal.
                if (asynchronous) await compressor.DisposeAsync().ConfigureAwait(false);
                else compressor.Dispose();
            }
            await output.Finish().ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(batch); }
    }
}
