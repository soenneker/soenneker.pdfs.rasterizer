using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal static class PdfLegacyFilters
{
    private static readonly SearchValues<byte> HexDigits = SearchValues.Create("0123456789abcdefABCDEF"u8);

    private static readonly sbyte[] Nibbles = BuildNibbles();

    private static sbyte[] BuildNibbles()
    {
        var table = new sbyte[256];
        Array.Fill(table, (sbyte)-1);
        foreach (byte c in "\0\t\n\f\r "u8) table[c] = -2;
        for (int i = 0; i < 10; i++) table['0' + i] = (sbyte)i;
        for (int i = 0; i < 6; i++) table['A' + i] = table['a' + i] = (sbyte)(10 + i);
        return table;
    }

    internal static byte[] Hex(ReadOnlySpan<byte> data, long budget, CancellationToken token)
    {
        if (!data.IsEmpty) token.ThrowIfCancellationRequested();
        int marker = data.IndexOf((byte)'>');
        long limit = Math.Min(64L * 1024 * 1024, budget);
        if (marker >= 0 && (marker & 1) == 0 && marker / 2 <= limit && !data[..marker].ContainsAnyExcept(HexDigits))
        {
            byte[] bytes = GC.AllocateUninitializedArray<byte>(marker / 2);
            for (int offset = 0; offset < marker; offset += 4096)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(4096, marker - offset);
                if (Convert.FromHexString(data.Slice(offset, count), bytes.AsSpan(offset / 2), out _, out _) != OperationStatus.Done)
                    throw new InvalidDataException("Invalid ASCIIHex digit.");
            }
            return bytes;
        }

        int digits = 0;
        for (int start = 0; start < marker;)
        {
            token.ThrowIfCancellationRequested();
            int end = start + Math.Min(marker - start, 4096);
            for (; start < end; start++)
                digits += Nibbles[data[start]] >= 0 ? 1 : 0;
        }
        int length = digits / 2 + (digits & 1);
        // Keep error ordering when checking malformed or over-budget input.
        byte[] result = length > limit ? [] : new byte[length];
        int written = 0, high = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int n = Nibbles[data[i]];
            if (n < 0)
            {
                if (n == -2) continue;
                if (i != marker) throw new InvalidDataException("Invalid ASCIIHex digit.");
                if (high >= 0)
                {
                    if (written >= limit) throw new InvalidDataException("PDF decoded stream limit exceeded.");
                    result[written] = (byte)(high << 4);
                }
                return result;
            }
            if (high < 0) high = n;
            else
            {
                if (written >= limit) throw new InvalidDataException("PDF decoded stream limit exceeded.");
                if (written < result.Length) result[written] = (byte)((high << 4) | n);
                written++;
                high = -1;
            }
        }
        throw new InvalidDataException("Missing ASCIIHex end marker.");
    }

    internal static byte[] RunLength(ReadOnlySpan<byte> data, long budget, CancellationToken token)
    {
        int length = RunLengthSize(data, budget, token);
        byte[] result = new byte[length];
        int written = 0;
        for (int i = 0; written < length;)
        {
            token.ThrowIfCancellationRequested();
            int header = data[i++];
            int run = header < 128 ? header + 1 : 257 - header;
            Span<byte> destination = result.AsSpan(written, run);
            if (header < 128)
            {
                data.Slice(i, run).CopyTo(destination);
                i += run;
            }
            else
                destination.Fill(data[i++]);
            written += run;
        }
        return result;
    }

    private static int RunLengthSize(ReadOnlySpan<byte> data, long budget, CancellationToken token)
    {
        int length = 0;
        long limit = Math.Min(64L * 1024 * 1024, budget);
        for (int pos = 0; pos < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = data[pos++];
            if (n == 128) return length;
            int count = n < 128 ? n + 1 : 257 - n;
            length += count;
            if (length > limit) throw new InvalidDataException("PDF decoded stream limit exceeded.");
            if (n < 128)
            {
                _ = data.Slice(pos, count);
                pos += count;
            }
            else
                _ = data[pos++];
        }
        throw new InvalidDataException("Missing RunLength end marker.");
    }

    internal static byte[] Lzw(ReadOnlySpan<byte> data, int earlyChange, long budget, CancellationToken token)
    {
        if (earlyChange is not (0 or 1)) throw new InvalidDataException("Invalid LZW EarlyChange.");
        byte[] workspace = ArrayPool<byte>.Shared.Rent(16384);
        byte[] output = [];
        try
        {
            return DecodeLzw(data, earlyChange, budget, token, workspace, ref output);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workspace, clearArray: true);
            if (output.Length != 0) ArrayPool<byte>.Shared.Return(output, clearArray: true);
        }
    }

    private static byte[] DecodeLzw(ReadOnlySpan<byte> data, int earlyChange, long budget, CancellationToken token, Span<byte> workspace, ref byte[] output)
    {
        int written = 0;
        long limit = Math.Min(64L * 1024 * 1024, budget);
        // Only entries below next are readable. A clear code resets that boundary.
        Span<ushort> prefix = MemoryMarshal.Cast<byte, ushort>(workspace[..8192]);
        Span<byte> suffix = workspace.Slice(8192, 4096);
        Span<byte> stack = workspace.Slice(12288, 4096);
        int previous = -1, next = 258, width = 9, offset = 0, bits = 0;
        uint buffer = 0;
        byte first = 0;
        while (true)
        {
            while (bits < width)
            {
                if (offset == data.Length) throw new InvalidDataException("Missing LZW end marker.");
                buffer = (buffer << 8) | data[offset++];
                bits += 8;
            }
            token.ThrowIfCancellationRequested();
            bits -= width;
            int code = (int)(buffer >> bits) & ((1 << width) - 1);
            if (code == 257) return output.AsSpan(0, written).ToArray();
            if (code == 256) { previous = -1; next = 258; width = 9; continue; }
            if (code > next || code >= 256 && previous < 0) throw new InvalidDataException("Invalid LZW dictionary reference.");
            int current = code, start = stack.Length;
            if (current == next) { stack[--start] = first; current = previous; }
            while (current >= 258)
            {
                stack[--start] = suffix[current];
                current = prefix[current];
            }
            first = (byte)current;
            stack[--start] = first;
            int count = stack.Length - start;
            if (written + count > limit) throw new InvalidDataException("PDF decoded stream limit exceeded.");
            if (written + count > output.Length)
            {
                int capacity = output.Length == 0 ? Math.Clamp(data.Length, 256, 16384) : output.Length * 2;
                byte[] expanded = ArrayPool<byte>.Shared.Rent(Math.Max(written + count, capacity));
                if (output.Length != 0)
                {
                    output.AsSpan(0, written).CopyTo(expanded);
                    ArrayPool<byte>.Shared.Return(output, clearArray: true);
                }
                output = expanded;
            }
            if (count == 1) output[written] = first;
            else stack[start..].CopyTo(output.AsSpan(written));
            written += count;
            if (previous >= 0 && next < 4096)
            {
                prefix[next] = (ushort)previous;
                suffix[next++] = first;
                if (width < 12 && next + earlyChange == 1 << width) width++;
            }
            previous = code;
        }
    }
}
