using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class Jbig2GenericRegion
{
    internal static byte[] Decode(ReadOnlyMemory<byte> segment, int width, int height, long budget, CancellationToken cancellation)
    {
        int flags = segment.Span[17], template = (flags >> 1) & 3;
        if ((flags & 0xf1) != 0) throw new NotSupportedException("Unsupported JBIG2 generic region flags.");
        int stride = (width + 7) / 8, size = checked(stride * height);
        int contextBits = template switch { 0 => 16, 1 => 13, _ => 10 };
        if (size + (1 << contextBits) > budget || (long)width * height * contextBits > 256_000_000)
            throw new InvalidDataException("JBIG2 arithmetic region exceeds budget.");
        var image = new byte[size];
        var contexts = new byte[1 << contextBits];
        var offsets = new List<(int X, int Y)>();
        int pos = 18;
        (int X, int Y) Adaptive()
        {
            int x = (sbyte)segment.Span[pos++], y = (sbyte)segment.Span[pos++];
            if (y > 0 || y == 0 && x >= 0) throw new InvalidDataException("Non-causal JBIG2 adaptive pixel.");
            return (x, y);
        }
        var a1 = Adaptive();
        void Row(int y, int start, int end) { for (int x = start; x <= end; x++) offsets.Add((x, y)); }
        if (template == 0)
        {
            var a2 = Adaptive(); var a3 = Adaptive(); var a4 = Adaptive();
            offsets.Add(a4); Row(-2, -1, 1); offsets.Add(a3);
            offsets.Add(a2); Row(-1, -2, 2); offsets.Add(a1); Row(0, -4, -1);
        }
        else if (template == 1) { Row(-2, -1, 2); Row(-1, -2, 2); offsets.Add(a1); Row(0, -3, -1); }
        else if (template == 2) { Row(-2, -1, 1); Row(-1, -2, 1); offsets.Add(a1); Row(0, -2, -1); }
        else { Row(-1, -3, 1); offsets.Add(a1); Row(0, -4, -1); }

        int typical = template switch { 0 => 0b10011_0110010_0101, 1 => 0b0011_110010_101, 2 => 0b001_11001_01, _ => 0b011001_0101 };
        var decoder = new MqDecoder(segment[pos..]);
        int copy = 0;
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((flags & 8) != 0) copy ^= decoder.Bit(ref contexts[typical]);
            if (copy != 0)
            {
                if (y > 0) Array.Copy(image, (y - 1) * stride, image, y * stride, stride);
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                int context = 0;
                foreach (var offset in offsets)
                {
                    int col = x + offset.X, row = y + offset.Y;
                    int bit = (uint)col < (uint)width && row >= 0 ? (image[stride * row + col / 8] >> (7 - (col & 7))) & 1 : 0;
                    context = (context << 1) | bit;
                }
                if (decoder.Bit(ref contexts[context]) != 0) image[stride * y + x / 8] |= (byte)(128 >> (x & 7));
            }
        }
        return image;
    }
}
