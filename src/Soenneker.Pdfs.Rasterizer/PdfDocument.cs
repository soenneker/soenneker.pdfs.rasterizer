using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfDocument
{
    private static readonly string[] _inheritedPageKeys = ["/MediaBox", "/CropBox", "/Resources", "/Rotate"];
    private readonly byte[] _data;
    private readonly int _offsetBase;
    private readonly HashSet<int> _indexed = new();
    private int _xrefEntries;
    private long _xrefBudget = 64 * 1024 * 1024;
    private readonly Dictionary<PdfReference, int> _offsets = new();
    private readonly Dictionary<PdfReference, (byte[] Bytes, int Offset, int End)> _compressed = new();
    private readonly List<Dictionary<string, object>> _pages = new();
    private readonly Dictionary<string,object>? _layerProperties;
    internal PdfOptionalContent? Layers { get; private set; }
    internal PdfDocument WithLayerView(PdfLayerView settings,CancellationToken cancellation)
    {
        var view=ForRender(cancellation);
        if (_layerProperties!=null) view.Layers=new(view,_layerProperties,settings);
        return view;
    }
    private Dictionary<string, byte[]> _suppliedFonts = new(StringComparer.Ordinal);
    internal PdfDocument WithTrueTypeFont(string name, byte[] bytes)
    {
        var view = (PdfDocument)MemberwiseClone();
        view._suppliedFonts = new(_suppliedFonts, StringComparer.Ordinal) { [name] = bytes };
        return view;
    }

    internal byte[]? SuppliedFont(string name) => _suppliedFonts.GetValueOrDefault(name);
    private readonly XfaPage[]? _xfaPages;
    internal string? DynamicLayoutFailure { get; }
    internal XfaPage? XfaPage(int index) => _xfaPages?[index];
    internal object? AcroForm { get; }
    internal Dictionary<string, string>? PreviewSubstitutions { get; private set; }
    internal int Count => _xfaPages?.Length ?? _pages.Count;

    internal PdfRasterizerLimits Limits { get; }
    internal PdfParseBudget Budget { get; private set; }

    // The indexes and page tree are read-only after construction. Each render
    // has its own cancellation token and parsing allowance, including concurrent renders.
    internal PdfDocument ForRender(CancellationToken cancellation, Dictionary<string, string>? substitutions = null)
    {
        var view = (PdfDocument)MemberwiseClone();
        view.PreviewSubstitutions = substitutions;
        view.Budget = new PdfParseBudget(Limits.MaxParsedValues, cancellation);
        return view;
    }

    internal PdfDocument(byte[] data, PdfRasterizerLimits limits, CancellationToken cancellation)
    {
        _data = data;
        Limits = limits;
        Budget = new(limits.MaxParsedValues, cancellation);
        _xrefBudget = Math.Min(_xrefBudget, limits.MaxDecodedBytes);
        cancellation.ThrowIfCancellationRequested();
        int header = data.AsSpan(0, Math.Min(1024, data.Length)).IndexOf("%PDF-"u8);
        if (header < 0) throw new InvalidDataException("Expected a PDF header.");
        int start = data.AsSpan().LastIndexOf("startxref"u8);
        if (start < 0) throw new InvalidDataException("Missing startxref.");
        var reader = new PdfReader(data, Budget, start);
        reader.Expect("startxref");
        bool hasOffset = int.TryParse(reader.Token(), NumberStyles.None, CultureInfo.InvariantCulture, out int offset);
        if (header > 0 && (!hasOffset || LooksLikeIndex(data, (long)header + offset) || !LooksLikeIndex(data, offset)))
            _offsetBase = header;
        long address = (long)_offsetBase + offset;
        bool repaired = !hasOffset || !LooksLikeIndex(data, address);
        if (!repaired) offset = (int)address;
        if (repaired) offset = FindFinalClassicTable(data, start);
        var revisions = new HashSet<int>();
        var supplements = new HashSet<int>();
        var groups = new Dictionary<int, Dictionary<int, int>>();
        object? root = null;
        while (true)
        {
            if ((uint)offset >= data.Length || !revisions.Add(offset) || revisions.Count > 128)
                throw new InvalidDataException("Invalid or cyclic PDF revision chain.");
            reader = new PdfReader(data, Budget, offset);
            var trailer = reader.Token() == "xref" ? ReadClassicTable(reader, groups, supplements) : ReadCrossReferenceStream(offset, groups);
            if (repaired)
            {
                if (reader.Token() != "startxref" || reader.Position != start + 9)
                    throw new InvalidDataException("Recovered cross-reference table does not end at the final trailer.");
                repaired = false;
            }
            Reject(trailer, "/Encrypt");
            root ??= trailer.GetValueOrDefault("/Root");
            if (!trailer.TryGetValue("/Prev", out var previous)) break;
            offset = checked(_offsetBase + Integer(previous));
        }
        LoadCompressedObjects(groups);
        var catalog = Dictionary(root ?? throw new InvalidDataException("PDF has no catalog."));
        if (catalog.TryGetValue("/OCProperties",out var layers))
        {
            _layerProperties=Dictionary(layers);
            Layers=new(this,_layerProperties,new());
        }
        bool needsLayout = catalog.TryGetValue("/NeedsRendering", out var dynamicLayout) && Equals(Resolve(dynamicLayout), "true");
        AcroForm = catalog.GetValueOrDefault("/AcroForm");
        Visit(catalog["/Pages"], new(), new(), 0);
        if (AcroForm != null && Resolve(AcroForm) is Dictionary<string, object> form &&
            form.TryGetValue("/XFA", out var source) && !Equals(source, "null"))
        {
            try
            {
                var packets = XfaPackets.Read(this, source, needsLayout, ref _xrefBudget);
                if (needsLayout || packets.Dynamic) _xfaPages = XfaLayout.Build(this, packets);
            }
            catch (NotSupportedException e) { DynamicLayoutFailure = $"Unsupported XFA dynamic layout: {e.Message}"; }
        }
        else if (needsLayout && AcroForm != null) DynamicLayoutFailure = "Missing XFA dynamic layout data.";
        Budget = new(limits.MaxParsedValues, default);
    }

    private static bool LooksLikeIndex(byte[] data, long offset)
    {
        if (offset < 0 || offset >= data.Length) return false;
        var header = data.AsSpan((int)offset, Math.Min(data.Length - (int)offset, 256));
        while (!header.IsEmpty && header[0] is 0 or 9 or 10 or 12 or 13 or 32) header = header[1..];
        if (header.StartsWith("xref"u8) || !header.IsEmpty && header[0] == '%') return true;
        // A stream index begins with an indirect object declaration. Ordinary
        // numeric content at a wrong offset must not be mistaken for that header.
        for (int field = 0; field < 2; field++)
        {
            int digits = 0;
            while (digits < header.Length && header[digits] is >= (byte)'0' and <= (byte)'9') digits++;
            if (digits == 0 || digits == header.Length || header[digits] is not (0 or 9 or 10 or 12 or 13 or 32 or 37)) return false;
            header = header[digits..];
            while (!header.IsEmpty && header[0] is 0 or 9 or 10 or 12 or 13 or 32) header = header[1..];
            if (!header.IsEmpty && header[0] == '%') return true;
        }
        return header.StartsWith("obj"u8);
    }

    // Accept an intact final classic index with a damaged pointer. Keep recovery
    // bounded and require the parsed trailer to end at this revision's startxref.
    private static int FindFinalClassicTable(byte[] data, int start)
    {
        int floor = Math.Max(0, start - 1024 * 1024);
        var tail = data.AsSpan(floor, start - floor);
        while (!tail.IsEmpty)
        {
            int at = tail.LastIndexOf("xref"u8);
            if (at < 0) break;
            int pos = floor + at;
            if (pos > 0 && data[pos-1] is 10 or 13 && data[pos+4] is 9 or 10 or 13 or 32)
                return pos;
            tail = tail[..at];
        }
        throw new InvalidDataException("Cannot locate the final PDF cross-reference table.");
    }

    private Dictionary<string, object> ReadClassicTable(PdfReader reader, Dictionary<int, Dictionary<int, int>> groups, HashSet<int> supplements)
    {
        var records = new List<(int Number, int Generation, int Offset)>();
        string token;
        while ((token = reader.Token()) != "trailer")
        {
            int first = Integer(token);
            int count = reader.Integer();
            CountEntries(count);
            for (int i = 0; i < count; i++)
            {
                int address = reader.Integer();
                int generation = reader.Integer();
                string kind = reader.Token();
                if (kind == "n") address = checked(address + _offsetBase);
                int number = checked(first + i);
                if (number < 0 || kind != "f" && (kind != "n" || (uint)address >= _data.Length))
                    throw new InvalidDataException("Invalid xref entry.");
                records.Add((number, generation, kind == "f" ? -1 : address));
            }
        }
        var trailer = (Dictionary<string, object>)reader.Value();
        Reject(trailer, "/Encrypt");
        if (trailer.TryGetValue("/XRefStm", out var stream))
        {
            int offset = checked(_offsetBase + Integer(stream));
            if ((uint)offset >= _data.Length) throw new InvalidDataException("Invalid supplemental xref offset.");
            // Supplemental entries override the table in the same revision. Newer revisions still take precedence.
            if (supplements.Add(offset)) ReadCrossReferenceStream(offset, groups);
        }
        foreach (var record in records)
        {
            if (_indexed.Add(record.Number) && record.Offset >= 0)
                _offsets.Add(new(record.Number, record.Generation), record.Offset);
        }
        return trailer;
    }

    private Dictionary<string, object> ReadCrossReferenceStream(int offset, Dictionary<int, Dictionary<int, int>> groups)
    {
        var reader = new PdfReader(_data, Budget, offset);
        reader.Integer();
        reader.Integer();
        reader.Expect("obj");
        var header = (Dictionary<string, object>)reader.Value();
        if (!Equals(header["/Type"], "/XRef")) throw new InvalidDataException("Expected xref table or stream.");
        Reject(header, "/Encrypt", "/XRefStm", "/F");
        var raw = reader.Stream(Integer(header["/Length"]));
        var bytes = PdfStreamFilters.Decode(this, header, raw, Budget.Cancellation, ref _xrefBudget);
        var widths = (List<object>)header["/W"];
        if (widths.Count != 3) throw new InvalidDataException("Invalid xref stream widths.");
        int[] w = [Integer(widths[0]), Integer(widths[1]), Integer(widths[2])];
        int size = Integer(header["/Size"]);
        if (size > 250_000 || Array.Exists(w, n => n > 8)) throw new InvalidDataException("Cross-reference stream exceeds limits.");
        var ranges = header.TryGetValue("/Index", out var rangesValue) ? (List<object>)rangesValue : ["0", header["/Size"]];
        if (ranges.Count % 2 != 0) throw new InvalidDataException("Invalid xref stream ranges.");
        int position = 0, previousEnd = 0;
        for (int range = 0; range < ranges.Count; range += 2)
        {
            int first = Integer(ranges[range]), count = Integer(ranges[range + 1]);
            int end = checked(first + count);
            if (first < previousEnd || end > size) throw new InvalidDataException("Invalid xref stream range.");
            previousEnd = end;
            CountEntries(count);
            for (int number = first; number < end; number++)
            {
                if ((number & 4095) == 0) Budget.Cancellation.ThrowIfCancellationRequested();
                int type = w[0] == 0 ? 1 : Field(w[0]);
                int value = Field(w[1]), extra = Field(w[2]);
                if (!_indexed.Add(number)) continue;
                if (type == 1)
                {
                    value = checked(value + _offsetBase);
                    if ((uint)value >= _data.Length) throw new InvalidDataException("Invalid xref offset.");
                    _offsets.Add(new(number, extra), value);
                }
                else if (type == 2)
                {
                    if (!groups.TryGetValue(value, out var items)) groups.Add(value, items = new());
                    items.Add(extra, number);
                }
                else if (type != 0) throw new NotSupportedException("Unsupported xref entry type.");
            }
        }
        if (position != bytes.Length) throw new InvalidDataException("Unexpected xref stream length.");
        return header;

        int Field(int width)
        {
            int value = 0;
            for (int i = 0; i < width; i++) value = checked(value * 256 + bytes[position++]);
            return value;
        }
    }

    private void CountEntries(int count)
    {
        _xrefEntries = checked(_xrefEntries + count);
        if (_xrefEntries > 250_000) throw new InvalidDataException("PDF cross-reference tables exceed the object limit.");
    }

    private void LoadCompressedObjects(Dictionary<int, Dictionary<int, int>> groups)
    {
        foreach (var (group, items) in groups)
        {
            var (info, contents) = ReadStream(new PdfReference(group, 0), Budget.Cancellation, ref _xrefBudget);
            if (!Equals(info["/Type"], "/ObjStm")) throw new InvalidDataException("Expected an object stream.");
            int count = Integer(info["/N"]), first = Integer(info["/First"]);
            if (count > 250_000 || first > contents.Length) throw new InvalidDataException("Invalid object stream dimensions.");
            var ids = new PdfReader(contents, Budget, 0, first);
            int previousOffset = -1;
            int? previousNumber = null;
            for (int i = 0; i < count; i++)
            {
                int number = ids.Integer(), address = checked(first + ids.Integer());
                if (address >= contents.Length || address <= previousOffset) throw new InvalidDataException("Invalid compressed object offset.");
                if (previousNumber.HasValue) _compressed.Add(new(previousNumber.Value, 0), (contents, previousOffset, address));
                previousNumber = null;
                previousOffset = address;
                if (!items.Remove(i, out int expected)) continue;
                if (expected != number) throw new InvalidDataException("Compressed object number mismatch.");
                previousNumber = number;
            }
            if (previousNumber.HasValue) _compressed.Add(new(previousNumber.Value, 0), (contents, previousOffset, contents.Length));
            if (items.Count != 0) throw new InvalidDataException("Missing compressed objects.");
        }

    }

    private static int Integer(object value) => int.Parse((string)value, NumberStyles.None, CultureInfo.InvariantCulture);

    private PdfReader Open(PdfReference reference)
    {
        if (!_offsets.TryGetValue(reference, out int offset)) throw new InvalidDataException("Missing PDF object.");
        var reader = new PdfReader(_data, Budget, offset);
        if (reader.Integer() != reference.Number || reader.Integer() != reference.Generation) throw new InvalidDataException("Invalid object header.");
        reader.Expect("obj");
        return reader;
    }

    internal object Resolve(object value)
    {
        if (value is not PdfReference reference) return value;
        if (_compressed.TryGetValue(reference, out var entry)) return new PdfReader(entry.Bytes, Budget, entry.Offset, entry.End).Value();
        return Open(reference).Value();
    }
    internal Dictionary<string, object> Dictionary(object value) => (Dictionary<string, object>)Resolve(value);
    internal object? OptionalValue(object value) =>
        value is PdfReference reference && !_compressed.ContainsKey(reference) && !_offsets.ContainsKey(reference) ? null : Resolve(value);
    internal List<object> ArrayValue(object value) => (List<object>)Resolve(value);
    internal float Number(object value) => ParseNumber((string)Resolve(value));

    internal static float ParseNumber(string token) => ParseNumber(token.AsSpan());

    internal static float ParseNumber(ReadOnlySpan<char> token)
    {
        float number = float.Parse(token, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (!float.IsFinite(number)) throw new InvalidDataException("Expected a finite PDF number.");
        return number;
    }

    private void Visit(object node, Dictionary<string, object> inherited, HashSet<PdfReference> visited, int depth)
    {
        if (visited.Count >= 25_000 || depth > 64 || node is not PdfReference reference || !visited.Add(reference))
            throw new InvalidDataException("Invalid PDF page tree.");
        var page = Dictionary(node);
        foreach (var pair in inherited) page.TryAdd(pair.Key, pair.Value);
        if (Equals(page["/Type"], "/Page"))
        {
            if (_pages.Count >= Limits.MaxPages) throw new InvalidDataException("PDF page count limit exceeded.");
            _pages.Add(page);
            return;
        }
        if (!Equals(page["/Type"], "/Pages")) throw new InvalidDataException("Unknown page tree node.");
        var defaults = new Dictionary<string, object>();
        foreach (string key in _inheritedPageKeys)
            if (page.TryGetValue(key, out var value)) defaults.Add(key, value);
        foreach (object child in ArrayValue(page["/Kids"])) Visit(child, defaults, visited, depth + 1);
    }

    internal Dictionary<string, object> Page(int index) => _xfaPages == null ? _pages[index] : _xfaPages[index].Page;

    internal static void Reject(Dictionary<string, object> dict, params ReadOnlySpan<string> keys)
    {
        foreach (string key in keys)
            if (dict.ContainsKey(key)) throw new NotSupportedException($"Unsupported PDF feature {key}.");
    }

    internal (Dictionary<string, object> Header, byte[] Bytes) ReadStream(object value, CancellationToken cancellation, ref long remaining, Func<object, object>? resolveColorSpace = null, bool reduceJpeg = false)
    {
        var reader = Open((PdfReference)value);
        var header = (Dictionary<string, object>)reader.Value();
        Reject(header, "/F");
        if (resolveColorSpace != null && header.TryGetValue("/ColorSpace", out var space)) header["/ColorSpace"] = resolveColorSpace(space);
        int length = int.Parse((string)Resolve(header["/Length"]), CultureInfo.InvariantCulture);
        var raw = reader.Stream(length);
        return (header, PdfStreamFilters.Decode(this, header, raw, cancellation, ref remaining, reduceJpeg: reduceJpeg));
    }

    internal byte[] ReadLayoutStream(object reference) => ReadStream(reference, Budget.Cancellation, ref _xrefBudget).Bytes;

    internal static void CopyBounded(Stream input, MemoryStream output, CancellationToken cancellation = default, long limit = 64 * 1024 * 1024)
    {
        Span<byte> buffer = stackalloc byte[8192];
        int count;
        cancellation.ThrowIfCancellationRequested();
        limit = Math.Min(limit, 64 * 1024 * 1024);
        while ((count = input.Read(buffer[..(int)Math.Min(buffer.Length, limit - output.Length + 1)])) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (output.Length + count > limit) throw new InvalidDataException("PDF input or decoded content exceeds the byte limit.");
            output.Write(buffer[..count]);
        }
    }
}
