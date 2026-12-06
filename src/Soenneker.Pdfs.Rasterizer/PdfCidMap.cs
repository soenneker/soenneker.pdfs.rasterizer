using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Collections.Concurrent;

namespace Soenneker.Pdfs.Rasterizer;

// Encoding CMaps map character bytes to CIDs independently of ToUnicode.
internal sealed class PdfCidMap
{
    internal bool Vertical { get; private set; }
    private readonly List<(ulong Low, ulong High)> _spaces = [];
    private readonly SortedList<ulong, (ulong End, int Cid)> _ranges = new();

    private PdfCidMap? _parent;
    private readonly SortedList<ulong, (ulong End, int Cid)> _missing = new();
    private string? _name;

    private static readonly ConcurrentDictionary<string,PdfCidMap> Predefined = new(StringComparer.Ordinal);

    private static PdfCidMap Named(string name) => Predefined.GetOrAdd(name, static key => new PdfCidMap(key));

    private PdfCidMap(string name)
    {
        _name = name;
        if (name is "/Identity-H" or "/Identity-V")
        {
            Vertical = name == "/Identity-V";
            _spaces.Add((0x10000, 0x1ffff));
            _ranges.Add(0x10000, (0x1ffff, 0));
            return;
        }
        if (name.Length is < 2 or > 64 || name[0] != '/') throw new NotSupportedException("Unknown predefined CMap.");
        using var source = typeof(PdfCidMap).Assembly.GetManifestResourceStream("AdobeCMaps.zip")!;
        using var archive = new ZipArchive(source);
        var entry = archive.GetEntry(name[1..]) ?? throw new NotSupportedException($"Unknown predefined CMap {name}.");
        using var reader = new BinaryReader(entry.Open(), Encoding.ASCII);
        Vertical = reader.ReadByte() != 0;
        int length = reader.ReadByte();
        if (length > 0) _parent = Named("/" + Encoding.ASCII.GetString(reader.ReadBytes(length)));
        int count = reader.ReadInt32();
        for (int i=0; i<count; i++) _spaces.Add((reader.ReadUInt64(), reader.ReadUInt64()));
        void ReadRanges(SortedList<ulong,(ulong End,int Cid)> target)
        {
            int size = reader.ReadInt32();
            target.Capacity = size;
            for (int i=0; i<size; i++) target.Add(reader.ReadUInt64(), (reader.ReadUInt64(), reader.ReadUInt16()));
        }
        ReadRanges(_ranges);
        ReadRanges(_missing);
    }

    internal static PdfCidMap Load(PdfDocument doc, object entry, Func<object, byte[]> readStream, int depth = 0)
    {
        if (depth >= 16) throw new InvalidDataException("Excessive CMap inheritance depth.");
        if (doc.Resolve(entry) is string name) return Named(name);
        var settings = doc.Dictionary(entry);
        var parent = settings.TryGetValue("/UseCMap", out var inherited) ? Load(doc, inherited, readStream, depth + 1) : null;
        var result = new PdfCidMap(readStream(entry), doc.Budget, parent);
        if (settings.TryGetValue("/CMapName", out var mapName)) result._name = doc.Resolve(mapName) as string;
        if (settings.TryGetValue("/WMode", out var mode)) result.Vertical = doc.Number(mode) switch
        {
            0 => false, 1 => true, _ => throw new InvalidDataException("Invalid CMap writing mode.")
        };
        return result;
    }

    private PdfCidMap(byte[] source, PdfParseBudget budget, PdfCidMap? parent)
    {
        _parent = parent;
        bool? vertical = null;
        string lastName = "";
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
        var missing = new List<(ulong Start, ulong End, int Cid)>();
        for (string token = reader.Token(); token.Length > 0; token = reader.Token())
        {
            budget.Value();
            if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) { count = n; continue; }
            if (token == "/CMapName") { _name = reader.Token(); continue; }
            if (token == "/WMode") { vertical = reader.Token() switch { "0" => false, "1" => true, _ => throw new InvalidDataException("Invalid CMap writing mode.") }; continue; }
            if (token == "usecmap")
            {
                _parent ??= Named(lastName);
                if (_parent._name != lastName) throw new InvalidDataException("CMap base name differs from its dictionary.");
                continue;
            }
            lastName = token;
            if (token is not ("begincidchar" or "begincidrange" or "begincodespacerange" or "beginnotdefrange" or "beginnotdefchar")) { count = 0; continue; }
            if (count > 65536 || ranges.Count + missing.Count + count > 131072) throw new InvalidDataException("Oversized CMap.");
            for (int i = 0; i < count; i++)
            {
                budget.Value();
                ulong first = Key(), last = token is "begincidchar" or "beginnotdefchar" ? first : Key();
                if (first > last || System.Numerics.BitOperations.Log2(first) / 8 != System.Numerics.BitOperations.Log2(last) / 8)
                    throw new InvalidDataException("Invalid CMap range.");
                if (token == "begincodespacerange")
                {
                    if (_spaces.Count >= 256) throw new InvalidDataException("Too many CMap codespaces.");
                    _spaces.Add((first, last));
                    continue;
                }
                int cid = int.Parse(reader.Token(), NumberStyles.None, CultureInfo.InvariantCulture);
                if (token is "beginnotdefrange" or "beginnotdefchar")
                {
                    if (cid > 65535) throw new InvalidDataException("Invalid fallback CID.");
                    missing.Add((first, last, cid));
                    continue;
                }
                if ((ulong)cid + last - first > 65535) throw new InvalidDataException("Invalid CID range.");
                ranges.Add((first, last, cid));
            }
            if (reader.Token() != "end" + token[5..]) throw new InvalidDataException("Invalid CMap block.");
            count = 0;
        }
        Vertical = vertical ?? _parent?.Vertical ?? false;
        if (_spaces.Count == 0 && _parent == null) throw new InvalidDataException("Missing CMap codespace.");
        AddRanges(ranges, _ranges);
        AddRanges(missing, _missing);
    }

    private static void AddRanges(List<(ulong Start, ulong End, int Cid)> values, SortedList<ulong, (ulong End, int Cid)> target)
    {
        values.Sort();
        ulong end = 0;
        foreach (var range in values)
        {
            if (range.Start <= end) throw new InvalidDataException("Overlapping CMap CID ranges.");
            target.Add(range.Start, (range.End, range.Cid));
            end = range.End;
        }
    }

    private int? Lookup(ulong code, bool fallback)
    {
        var ranges = fallback ? _missing : _ranges;
        int left = 0, right = ranges.Count;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (ranges.GetKeyAtIndex(mid) <= code) left = mid + 1;
            else right = mid;
        }
        if (left > 0)
        {
            var (end, cid) = ranges.GetValueAtIndex(left - 1);
            if (code <= end) return fallback ? cid : checked(cid + (int)(code - ranges.GetKeyAtIndex(left - 1)));
        }
        return _parent?.Lookup(code, fallback);
    }

    internal int Read(string text, ref int index)
    {
        ulong code = 1;
        for (int length = 1; length <= 4 && index < text.Length; length++)
        {
            code = (code << 8) | text[index++];
            for (PdfCidMap? map = this; map != null; map = map._parent)
                foreach (var (low, high) in map._spaces)
                    if (code >= low && code <= high)
                        return Lookup(code, false) ?? Lookup(code, true) ?? 0;
        }
        throw new InvalidDataException("Character outside the CMap codespace.");
    }
}
