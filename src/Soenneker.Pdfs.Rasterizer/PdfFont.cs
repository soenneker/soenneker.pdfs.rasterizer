using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class PdfFont
{
    private TrueTypeFont? Outlines { get; }
    internal PdfType3Font? Type3 { get; }
    internal Type1Font? Type1 { get; }
    internal CffFont? Cff { get; }
    internal float UnitsPerEm => Outlines?.UnitsPerEm ?? 1000;
    internal TrueTypeFont TrueType => Outlines ?? throw new InvalidDataException("Missing TrueType outlines.");
    internal bool Vertical { get; }
    private readonly Dictionary<int, (float Advance, float X, float Y)> _vertical = [];
    private readonly float _defaultY = 880, _defaultAdvance = -1000;

    internal (float Advance, float X, float Y) VerticalMetrics(int cid) =>
        _vertical.TryGetValue(cid, out var result) ? result : (_defaultAdvance, Width(cid) / 2, _defaultY);

    private bool Composite { get; }
    private readonly PdfCidMap? _map;
    private readonly byte[]? _glyphMap;
    private Dictionary<int, int>? _cidsByGlyph;
    private readonly Dictionary<int, float> _widths = new();
    private readonly float _defaultWidth;
    private readonly int[]? _simpleGlyphs;
    private readonly bool _standard;
    private readonly string? _substitutedFont;

    internal PdfFont(PdfDocument document, Dictionary<string, object> font, Func<object, byte[]> readStream)
    {
        Composite = Equals(font["/Subtype"], "/Type0");
        if (Composite)
        {
            object encoding = document.Resolve(font["/Encoding"]);
            Vertical = Equals(encoding, "/Identity-V");
            if (encoding is not ("/Identity-H" or "/Identity-V"))
            {
                _map = PdfCidMap.Load(document, font["/Encoding"], readStream);
                Vertical = _map.Vertical;
            }
            var descendants = document.ArrayValue(font["/DescendantFonts"]);
            if (descendants.Count != 1) throw new InvalidDataException("Invalid composite font descendant count.");
            font = document.Dictionary(descendants[0]);
            if (font["/Subtype"] is not ("/CIDFontType0" or "/CIDFontType2")) throw new NotSupportedException("Expected a CIDFontType2 descendant.");
            if (font.TryGetValue("/CIDToGIDMap", out var map) && !Equals(map, "/Identity"))
                _glyphMap = readStream(map);
            if (Vertical)
            {
                if (font.TryGetValue("/DW2", out var defaultMetrics))
                {
                    var values = document.ArrayValue(defaultMetrics);
                    if (values.Count != 2) throw new InvalidDataException("Invalid default vertical metrics.");
                    _defaultY = document.Number(values[0]); _defaultAdvance = document.Number(values[1]);
                }
                if (font.TryGetValue("/W2", out var vertical))
                {
                    var items = document.ArrayValue(vertical);
                    int i = 0;
                    while (i < items.Count)
                    {
                        int first = Code(document.Number(items[i++]));
                        var item = document.Resolve(items[i++]);
                        if (item is List<object> run)
                        {
                            for (int j = 0; j < run.Count; j += 3)
                                _vertical.Add(Code(first++), (document.Number(run[j]), document.Number(run[j + 1]), document.Number(run[j + 2])));
                        }
                        else
                        {
                            int last = Code(document.Number(item));
                            if (last < first) throw new InvalidDataException("Reversed vertical metric range.");
                            var metrics = (document.Number(items[i++]), document.Number(items[i++]), document.Number(items[i++]));
                            for (int cid = first; cid <= last; cid++)
                            {
                                document.Budget.Value();
                                _vertical.Add(cid, metrics);
                            }
                        }
                    }
                }
            }
            _defaultWidth = font.TryGetValue("/DW", out var dw) ? document.Number(dw) : 1000;
            if (font.TryGetValue("/W", out var w))
            {
                var entries = document.ArrayValue(w);
                for (int i = 0; i < entries.Count;)
                {
                    int first = Code(document.Number(entries[i++]));
                    var item = document.Resolve(entries[i++]);
                    if (item is List<object> run)
                    {
                        foreach (var width in run) _widths.Add(Code(first++), document.Number(width));
                    }
                    else
                    {
                        int end = Code(document.Number(item));
                        float width = document.Number(entries[i++]);
                        if (end < first) throw new InvalidDataException("Invalid CID width range.");
                        for (int code = first; code <= end; code++)
                        {
                            document.Budget.Value();
                            _widths.Add(code, width);
                        }
                    }
                }
            }
        }
        else
        {
            _standard = (font["/Subtype"] is "/Type1" or "/TrueType") &&
                (!font.TryGetValue("/FontDescriptor", out var fd) || !HasFontFile(document.Dictionary(fd)));
            if (!_standard && font["/Subtype"] is not ("/TrueType" or "/Type1" or "/Type3")) throw new NotSupportedException("Unsupported font outline format.");
            if (font.TryGetValue("/Widths", out var widths))
            {
                int first = Code(document.Number(font["/FirstChar"]));
                foreach (var width in document.ArrayValue(widths)) _widths.Add(first++, document.Number(width));
            }
            if (Equals(font["/Subtype"],"/Type3"))
            {
                Type3=new PdfType3Font(document,font,readStream);
                return;
            }
            if (_standard)
            {
                var name = (string)font["/BaseFont"];
                var supplied = document.SuppliedFont(name);
                Outlines = supplied == null ? StandardPdfFonts.Find(name) : new TrueTypeFont(supplied, false);
                if (Outlines == null)
                {
                    if (document.PreviewSubstitutions == null) throw new NotSupportedException($"Unsupported unembedded font {name}.");
                    var metadata = font.TryGetValue("/FontDescriptor", out var entry) ? document.Dictionary(entry) : null;
                    int flags = metadata?.TryGetValue("/Flags", out var bits) == true ? (int)document.Number(bits) : 0;
                    if ((flags & 4) != 0) throw new NotSupportedException($"Missing symbolic font {name}.");
                    string family = (flags & 1) != 0 ? "/Courier" : (flags & 2) != 0 ? "/Times" : "/Helvetica";
                    bool bold = (flags & 262144) != 0 || (metadata?.TryGetValue("/FontWeight", out var weight) == true && document.Number(weight) >= 600);
                    bool italic = (flags & 64) != 0;
                    string slant = family == "/Times" ? "Italic" : "Oblique";
                    string fallback = family + ((bold, italic) switch
                    {
                        (true, true) => "-Bold" + slant, (true, false) => "-Bold",
                        (false, true) => "-" + slant, _ => family == "/Times" ? "-Roman" : ""
                    });
                    Outlines = StandardPdfFonts.Find(fallback)!;
                    _substitutedFont = name;
                    document.PreviewSubstitutions[name] = fallback;
                }
                _simpleGlyphs = Outlines.MapUnicode(PdfFontEncoding.Map(document, font.GetValueOrDefault("/Encoding"), name is "/Symbol" or "/ZapfDingbats" ? name + "Encoding" : "/StandardEncoding"));
                return;
            }
        }
        if (!font.TryGetValue("/FontDescriptor", out var descriptor)) throw new NotSupportedException("Missing font descriptor.");
        var details = document.Dictionary(descriptor);
        byte[]? outlines = null;
        if (details.TryGetValue("/FontFile3", out var compact) && document.Dictionary(compact).GetValueOrDefault("/Subtype") is "/Type1C" or "/OpenType" or "/CIDFontType0C")
        {
            var bytes = readStream(compact);
            if (Equals(document.Dictionary(compact).GetValueOrDefault("/Subtype"), "/OpenType") &&
                bytes.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(bytes) is 0x10000 or 0x74727565)
                outlines = bytes;
            else
            {
                Cff = new CffFont(bytes, document.Budget);
                if (Composite != Cff.IsCid) throw new InvalidDataException("CFF charset and PDF font subtype differ.");
                if (!Composite) _simpleGlyphs = PdfFontEncoding.NamedGlyphMap(Cff.Encoding, Cff.Glyph, document, font.GetValueOrDefault("/Encoding"));
                return;
            }
        }
        if (!Composite && details.TryGetValue("/FontFile", out var type1))
        {
            var header = document.Dictionary(type1);
            Type1 = new Type1Font(readStream(type1), checked((int)document.Number(header["/Length1"])),
                checked((int)document.Number(header["/Length2"])), document.Budget);
            _simpleGlyphs = PdfFontEncoding.NamedGlyphMap(Type1.Encoding, Type1.Glyph, document, font.GetValueOrDefault("/Encoding"));
            return;
        }
        if (outlines == null)
        {
            outlines = details.TryGetValue("/FontFile2", out var file)
                ? readStream(file)
                : document.SuppliedFont((string)font["/BaseFont"]) ?? throw new NotSupportedException($"Missing TrueType font {font["/BaseFont"]}.");
        }
        bool explicitEncoding = !Composite && font.ContainsKey("/Encoding");
        Outlines = new TrueTypeFont(outlines, !Composite && !explicitEncoding);
        if (explicitEncoding) _simpleGlyphs = Outlines.MapUnicode(PdfFontEncoding.Map(document, font["/Encoding"]));
    }

    private static bool HasFontFile(Dictionary<string, object> descriptor) => descriptor.ContainsKey("/FontFile") || descriptor.ContainsKey("/FontFile2") || descriptor.ContainsKey("/FontFile3");

    internal int IdentityCidForUnicode(int scalar)
    {
        if (!Composite || _map != null || Outlines == null) return -1;
        int glyph = Outlines.MapUnicode([scalar])[0];
        if (glyph == 0 || glyph > ushort.MaxValue) return -1;
        if (_glyphMap == null) return glyph;
        if (_cidsByGlyph == null)
        {
            if ((_glyphMap.Length & 1) != 0 || _glyphMap.Length > 2 * 65536)
                throw new InvalidDataException("Invalid CIDToGIDMap length.");
            _cidsByGlyph = [];
            for (int cid = 0; cid < _glyphMap.Length / 2; cid++)
            {
                int id = BinaryPrimitives.ReadUInt16BigEndian(_glyphMap.AsSpan(2 * cid));
                if (id != 0) _cidsByGlyph.TryAdd(id, cid);
            }
        }
        return _cidsByGlyph.GetValueOrDefault(glyph, -1);
    }

    internal int ReadCode(string text, ref int index)
    {
        if (_map != null) return _map.Read(text, ref index);
        if (!Composite) return text[index++];
        if (index + 1 >= text.Length) throw new InvalidDataException("Incomplete Identity-H character code.");
        return (text[index++] << 8) | text[index++];
    }

    internal float Width(int code) => _widths.TryGetValue(code, out var width) ? (Type3==null?width:1000*width*Type3.Matrix.M11) :
        Type3!=null ? 0 :
        Composite ? _defaultWidth : _standard ? TrueType.Advance(Glyph(code)) : throw new NotSupportedException("Missing simple font width.");

    internal int Glyph(int code)
    {
        if (!Composite)
        {
            int glyph = _simpleGlyphs?[code] ?? TrueType.GlyphForByte((byte)code);
            if (glyph == 0 && _substitutedFont != null)
                throw new NotSupportedException($"Missing glyph for character code {code} in substitute for {_substitutedFont}.");
            return glyph;
        }
        if (Cff != null) return Cff.Glyph(code);
        return _glyphMap == null ? code : BinaryPrimitives.ReadUInt16BigEndian(_glyphMap.AsSpan(2 * code));
    }

    private static int Code(float value) => value is >= 0 and <= 65535 && value == MathF.Truncate(value)
        ? (int)value : throw new InvalidDataException("Invalid character identifier.");
}
