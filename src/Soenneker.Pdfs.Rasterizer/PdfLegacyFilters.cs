using System;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfLegacyFilters
{
    internal static byte[] Hex(ReadOnlySpan<byte> data, long budget, CancellationToken token)
    {
        using var output = new MemoryStream();
        int high = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int c = data[i];
            if (c is 0 or 9 or 10 or 12 or 13 or 32) continue;
            if (c == '>')
            {
                if (high >= 0) { Check(output, 1, budget); output.WriteByte((byte)(high << 4)); }
                return output.ToArray();
            }
            int n = c switch
            {
                >= 48 and <= 57 => c - 48,
                >= 65 and <= 70 => c - 55,
                >= 97 and <= 102 => c - 87,
                _ => throw new InvalidDataException("Invalid ASCIIHex digit.")
            };
            if (high < 0) high = n;
            else { Check(output, 1, budget); output.WriteByte((byte)((high << 4) | n)); high = -1; }
        }
        throw new InvalidDataException("Missing ASCIIHex end marker.");
    }

    internal static byte[] RunLength(ReadOnlySpan<byte> data, long budget, CancellationToken token)
    {
        using var output = new MemoryStream();
        Span<byte> repeat = stackalloc byte[128];
        for (int pos = 0; pos < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = data[pos++];
            if (n == 128) return output.ToArray();
            int count = n < 128 ? n + 1 : 257 - n;
            Check(output, count, budget);
            if (n < 128)
            {
                output.Write(data.Slice(pos, count));
                pos += count;
            }
            else
            {
                repeat[..count].Fill(data[pos++]);
                output.Write(repeat[..count]);
            }
        }
        throw new InvalidDataException("Missing RunLength end marker.");
    }

    internal static byte[] Lzw(ReadOnlySpan<byte> data, int earlyChange, long budget, CancellationToken token)
    {
        if (earlyChange is not (0 or 1)) throw new InvalidDataException("Invalid LZW EarlyChange.");
        using var output = new MemoryStream();
        var prefix = new ushort[4096];
        var suffix = new byte[4096];
        var stack = new byte[4096];
        int previous = -1, next = 258, width = 9, bit = 0;
        byte first = 0;
        while ((long)bit + width <= (long)data.Length * 8)
        {
            token.ThrowIfCancellationRequested();
            int code = 0;
            for (int j = 0; j < width; j++, bit++) code = (code << 1) | ((data[bit / 8] >> (7 - bit % 8)) & 1);
            if (code == 257) return output.ToArray();
            if (code == 256) { previous = -1; next = 258; width = 9; continue; }
            if (code > next || code >= 256 && previous < 0) throw new InvalidDataException("Invalid LZW dictionary reference.");
            int current = code, length = 0;
            if (current == next) { stack[length++] = first; current = previous; }
            while (current >= 258)
            {
                stack[length++] = suffix[current];
                current = prefix[current];
            }
            first = (byte)current;
            stack[length++] = first;
            Check(output, length, budget);
            for (int j = length - 1; j >= 0; j--) output.WriteByte(stack[j]);
            if (previous >= 0 && next < 4096)
            {
                prefix[next] = (ushort)previous;
                suffix[next++] = first;
                if (width < 12 && next + earlyChange == 1 << width) width++;
            }
            previous = code;
        }
        throw new InvalidDataException("Missing LZW end marker.");
    }

    private static void Check(MemoryStream output, int count, long budget)
    {
        if (output.Length + count > Math.Min(64L * 1024 * 1024, budget)) throw new InvalidDataException("PDF decoded stream limit exceeded.");
    }
}
