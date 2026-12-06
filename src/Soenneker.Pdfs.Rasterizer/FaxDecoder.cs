using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

// CCITT T.4/T.6 one-dimensional runs and two-dimensional pass, horizontal, and vertical modes.
internal sealed class FaxDecoder(ReadOnlyMemory<byte> input, CancellationToken cancellation)
{
    private int _bit;

    internal byte[] Decode(PdfDocument doc, Dictionary<string, object> image, Dictionary<string, object> options, long budget)
    {
        int Get(string key, int fallback) => options.TryGetValue(key, out var obj) ? int.Parse((string)doc.Resolve(obj), System.Globalization.CultureInfo.InvariantCulture) : fallback;
        bool Flag(string key) => options.TryGetValue(key, out var obj) && Equals(doc.Resolve(obj), "true");
        int width = Get("/Columns", 1728), rows = checked((int)doc.Number(image["/Height"])), k = Get("/K", 0);
        int declaredRows = Get("/Rows", 0);
        if (width < 1 || width > 250_000 || rows < 1 || doc.Number(image["/Width"]) != width ||
            declaredRows != 0 && declaredRows != rows || (long)width * rows > 128_000_000)
            throw new InvalidDataException("Invalid fax image dimensions.");
        if (Get("/DamagedRowsBeforeError", 0) != 0) throw new NotSupportedException("Damaged fax row recovery is unsupported.");
        bool blackIsOne = Flag("/BlackIs1"), byteAligned = Flag("/EncodedByteAlign"), requireEol = Flag("/EndOfLine");
        return DecodeRows(width, rows, k, blackIsOne, byteAligned, requireEol, budget);
    }

    internal int FinishInline(PdfDocument document, Dictionary<string, object> options)
    {
        bool endOfBlock = !options.TryGetValue("/EndOfBlock", out var end) || !Equals(document.Resolve(end), "false");
        int k = options.TryGetValue("/K", out var entry) ? checked((int)document.Number(entry)) : 0;
        if (endOfBlock)
        {
            int markers = k < 0 ? 2 : 6;
            for (int i = 0; i < markers; i++)
            {
                if (!TryEol()) throw new InvalidDataException("Missing inline fax end marker.");
                if (k > 0 && Bit() != 1) throw new InvalidDataException("Invalid fax return-to-control tag.");
            }
        }
        return (_bit + 7) / 8;
    }

    internal byte[] DecodeMmr(int width, int rows, long budget) => DecodeRows(width, rows, -1, true, false, false, budget);

    internal void EndMmrPlane()
    {
        int marker = 0;
        for (int i = 0; i < 24; i++) marker = (marker << 1) | Bit();
        if (marker != 0x001001) throw new InvalidDataException("Missing halftone MMR end marker.");
        _bit = (_bit + 7) & ~7;
    }

    private byte[] DecodeRows(int width, int rows, int k, bool blackIsOne, bool byteAligned, bool requireEol, long budget)
    {
        int stride = (width + 7) / 8, length = checked(stride * rows);
        if (length > budget) throw new InvalidDataException("Fax image exceeds stream budget.");
        var output = new byte[length];
        var reference = new List<int> { width, width };
        for (int y = 0; y < rows; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (byteAligned) _bit = (_bit + 7) & ~7;
            bool oneDimensional = k == 0;
            if (k >= 0)
            {
                bool eol = TryEol();
                if (requireEol && !eol) throw new InvalidDataException("Missing fax end of line.");
                if (k > 0) oneDimensional = Bit() == 1;
            }
            int x = 0, operations = 0;
            bool black = false;
            var row = output.AsSpan(y * stride, stride);
            while (x < width)
            {
                if (++operations > width * 3 + 32) throw new InvalidDataException("Fax row makes insufficient progress.");
                if (oneDimensional)
                {
                    int end = x + Run(black, width - x);
                    Paint(row, x, end, black);
                    x = end; black = !black;
                    continue;
                }
                int mode = Mode();
                if (mode == 4)
                {
                    int middle = x + Run(black, width - x);
                    int end = middle + Run(!black, width - middle);
                    Paint(row, x, middle, black);
                    Paint(row, middle, end, !black);
                    x = end;
                    continue;
                }
                int index = reference.BinarySearch(operations == 1 ? 0 : x + 1);
                if (index < 0) index = ~index;
                if ((index & 1) != (black ? 1 : 0)) index++;
                int b1 = index < reference.Count ? reference[index] : width;
                int stop = mode == 5 ? (index + 1 < reference.Count ? reference[index + 1] : width) : b1 + mode;
                if (stop < x || stop > width) throw new InvalidDataException("Invalid fax changing element.");
                Paint(row, x, stop, black);
                x = stop;
                if (mode != 5) black = !black;
            }
            reference.Clear();
            bool previous = false;
            for (int col = 0; col < width; col++)
            {
                bool value = (row[col / 8] & (128 >> (col % 8))) != 0;
                if (value != previous) reference.Add(col);
                previous = value;
            }
            reference.Add(width);
            reference.Add(width);
            if (!blackIsOne)
                for (int i = 0; i < row.Length; i++) row[i] = (byte)~row[i];
        }
        return output;
    }

    private int Bit()
    {
        if ((uint)(_bit / 8) >= input.Length) throw new InvalidDataException("Truncated fax bitstream.");
        int position = _bit++;
        return (input.Span[position / 8] >> (7 - position % 8)) & 1;
    }

    private bool TryEol()
    {
        int mark = _bit, zeros = 0;
        while (Bit() == 0)
        {
            if ((++zeros & 4095) == 0) cancellation.ThrowIfCancellationRequested();
        }
        if (zeros >= 11) return true;
        _bit = mark;
        return false;
    }

    private int Run(bool black, int available)
    {
        var table = black ? FaxRunCodes.Black : FaxRunCodes.White;
        int total = 0;
        while (true)
        {
            int key = 1, n;
            do
            {
                if (key >= 1 << 13) throw new InvalidDataException("Invalid fax run code.");
                key = (key << 1) | Bit();
            } while (!table.TryGetValue(key, out n));
            total += n;
            if (total > available) throw new InvalidDataException("Fax run exceeds row width.");
            if (n < 64) return total;
        }
    }

    private int Mode()
    {
        int zeros = 0;
        while (Bit() == 0)
            if (++zeros > 6) throw new InvalidDataException("Invalid two-dimensional fax mode.");
        return zeros switch
        {
            0 => 0,
            1 => Bit() == 1 ? 1 : -1,
            2 => 4,
            3 => 5,
            4 => Bit() == 1 ? 2 : -2,
            5 => Bit() == 1 ? 3 : -3,
            _ => throw new NotSupportedException("Uncompressed fax extension is unsupported.")
        };
    }

    private static void Paint(Span<byte> row, int from, int to, bool black)
    {
        if (!black) return;
        while (from < to && (from & 7) != 0) { row[from / 8] |= (byte)(128 >> (from % 8)); from++; }
        int bytes = (to - from) / 8;
        row.Slice(from / 8, bytes).Fill(255);
        from += bytes * 8;
        while (from < to) { row[from / 8] |= (byte)(128 >> (from % 8)); from++; }
    }
}
