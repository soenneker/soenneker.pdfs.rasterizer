using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

// Horizontal embedded CMaps map encoded character bytes to CIDs independently of ToUnicode.
internal sealed class PdfCidMap
{
    internal bool Vertical { get; private set; }
    private readonly List<(ulong Low, ulong High)> _spaces = [];
    private readonly SortedList<ulong, (ulong End, int Cid)> _ranges = new();

    internal PdfCidMap(byte[] source, PdfParseBudget budget)
    {
        var reader = new PdfReader(source, budget);
        ulong Key()
        {
            if (reader.Token() != "<") throw new InvalidDataException("Expected a hexadecimal CMap code.");
            string bytes = reader.ReadString("<");
            if (bytes.Length is < 1 or > 4) throw new InvalidDataException("Invalid CMap character width.");
            ulong key = 1;
            foreach (char value in bytes) key = (key << 8) | value;
            return key;
        }
        int count = 0;
        var ranges = new List<(ulong Start, ulong End, int Cid)>();
        for (string token = reader.Token(); token.Length > 0; token = reader.Token())
        {
            budget.Value();
            if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) { count = n; continue; }
            if (token == "/WMode") { Vertical = reader.Token() switch { "0" => false, "1" => true, _ => throw new InvalidDataException("Invalid CMap writing mode.") }; continue; }
            if (token is "usecmap" or "beginnotdefrange" or "beginnotdefchar") throw new NotSupportedException("Unsupported CMap mapping operator.");
            if (token is not ("begincidchar" or "begincidrange" or "begincodespacerange")) { count = 0; continue; }
            if (count > 65536 || ranges.Count + count > 131072) throw new InvalidDataException("Oversized CMap.");
            for (int i = 0; i < count; i++)
            {
                budget.Value();
                ulong first = Key(), last = token == "begincidchar" ? first : Key();
                if (first > last || System.Numerics.BitOperations.Log2(first) / 8 != System.Numerics.BitOperations.Log2(last) / 8)
                    throw new InvalidDataException("Invalid CMap range.");
                if (token == "begincodespacerange")
                {
                    if (_spaces.Count >= 256) throw new InvalidDataException("Too many CMap codespaces.");
                    _spaces.Add((first, last));
                    continue;
                }
                int cid = int.Parse(reader.Token(), NumberStyles.None, CultureInfo.InvariantCulture);
                if ((ulong)cid + last - first > 65535) throw new InvalidDataException("Invalid CID range.");
                ranges.Add((first, last, cid));
            }
            if (reader.Token() != "end" + token[5..]) throw new InvalidDataException("Invalid CMap block.");
            count = 0;
        }
        if (_spaces.Count == 0) throw new InvalidDataException("Missing CMap codespace.");
        ranges.Sort();
        ulong end = 0;
        foreach (var range in ranges)
        {
            if (range.Start <= end) throw new InvalidDataException("Overlapping CMap CID ranges.");
            _ranges.Add(range.Start, (range.End, range.Cid));
            end = range.End;
        }
    }

    internal int Read(string text, ref int index)
    {
        ulong code = 1;
        for (int length = 1; length <= 4 && index < text.Length; length++)
        {
            code = (code << 8) | text[index++];
            foreach (var (low, high) in _spaces)
            {
                if (code < low || code > high) continue;
                int left = 0, right = _ranges.Count;
                while (left < right)
                {
                    int mid = left + (right - left) / 2;
                    if (_ranges.GetKeyAtIndex(mid) <= code) left = mid + 1;
                    else right = mid;
                }
                if (left == 0) return 0;
                var (end, cid) = _ranges.GetValueAtIndex(left - 1);
                return code <= end ? checked(cid + (int)(code - _ranges.GetKeyAtIndex(left - 1))) : 0;
            }
        }
        throw new InvalidDataException("Character outside the CMap codespace.");
    }
}
