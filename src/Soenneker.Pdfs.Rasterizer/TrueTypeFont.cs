using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace Soenneker.Pdfs.Rasterizer;

/// <summary>Reads simple glyf outlines from an embedded, byte-mapped TrueType subset.</summary>
internal sealed class TrueTypeFont
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = new();
    private readonly ushort[] _glyphs = new ushort[256];
    internal int UnitsPerEm { get; }
    internal int GlyphCount { get; }

    internal TrueTypeFont(byte[] bytes, bool byteMap)
    {
        _data = bytes;
        var source = bytes.AsSpan();
        if (U32(source, 0) is not (0x10000 or 0x74727565)) throw new NotSupportedException("Expected a TrueType glyf font.");
        int count = U16(source, 4);
        for (int i = 0; i < count; i++)
        {
            int pos = 12 + 16 * i;
            string name = Encoding.ASCII.GetString(source.Slice(pos, 4));
            int offset = checked((int)U32(source, pos + 8));
            int length = checked((int)U32(source, pos + 12));
            _ = source.Slice(offset, length);
            _tables.Add(name, (offset, length));
        }
        UnitsPerEm = U16(Table("head"), 18);
        GlyphCount = U16(Table("maxp"), 4);
        if (UnitsPerEm == 0) throw new InvalidDataException("Invalid font units.");
        if (!byteMap) return;
        if (SymbolGlyphs() is { } symbols)
        {
            for (int i = 0; i < symbols.Length; i++) _glyphs[i] = checked((ushort)symbols[i]);
            return;
        }
        if (ReadMacRoman(_glyphs)) return;
        var codes=new int[256];
        for (int i=0;i<256;i++) codes[i]=i;
        var mapped=MapUnicode(codes);
        for (int i=0;i<256;i++) _glyphs[i]=checked((ushort)mapped[i]);
    }

    private bool ReadMacRoman(Span<ushort> glyphs)
    {
        var cmap = Table("cmap");
        for (int i = 0; i < U16(cmap, 2); i++)
        {
            int pos = 4 + i * 8;
            int platform = U16(cmap, pos);
            if (platform != 1 || U16(cmap, pos + 2) != 0) continue;
            var mapping = cmap[checked((int)U32(cmap, pos + 4))..];
            switch (U16(mapping, 0))
            {
                case 0:
                    for (int code = 0; code < 256; code++) glyphs[code] = mapping[6 + code];
                    return true;
                case 6:
                    int first = U16(mapping, 6), entries = U16(mapping, 8);
                    for (int j = 0; j < entries && first + j < 256; j++)
                        glyphs[first + j] = (ushort)U16(mapping, 10 + 2 * j);
                    return true;
            }
        }
        return false;
    }

    private ReadOnlySpan<byte> Table(string tag)
    {
        var (offset, length) = _tables[tag];
        return _data.AsSpan(offset, length);
    }

    private static int U16(ReadOnlySpan<byte> data, int pos) => BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);
    private static short I16(ReadOnlySpan<byte> data, int pos) => BinaryPrimitives.ReadInt16BigEndian(data[pos..]);
    private static uint U32(ReadOnlySpan<byte> data, int pos) => BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);

    internal float Advance(int glyph)
    {
        int count = U16(Table("hhea"), 34);
        if (count == 0) throw new InvalidDataException("Invalid font horizontal metrics.");
        return 1000f * U16(Table("hmtx"), 4 * Math.Min(glyph, count - 1)) / UnitsPerEm;
    }

    internal int[]? SymbolGlyphs()
    {
        var cmap = Table("cmap");
        for (int i = 0; i < U16(cmap, 2); i++)
        {
            int pos = 4 + i * 8;
            if (U16(cmap, pos) != 3 || U16(cmap, pos + 2) != 0) continue;
            var table = cmap[checked((int)U32(cmap, pos + 4))..];
            if (U16(table, 0) != 4) continue;
            int segments = U16(table, 6) / 2;
            int prefix = U16(table, 16 + 2 * segments) & 0xff00;
            var codes = new int[256];
            for (int j = 0; j < codes.Length; j++) codes[j] = prefix + j;
            return MapFormatFour(table, codes);
        }
        return null;
    }

    internal int[] MapUnicode(int[] codes)
    {
        var cmap = Table("cmap");
        for (int pass=0;pass<2;pass++)
        for (int i = 0; i < U16(cmap, 2); i++)
        {
            int pos = 4 + i * 8, platform = U16(cmap, pos), encoding = U16(cmap, pos + 2);
            if (platform != 0 && !(platform == 3 && encoding is 1 or 10)) continue;
            var table = cmap[checked((int)U32(cmap, pos + 4))..];
            int format=U16(table,0);
            if (format is 12 or 13)
            {
                table=table[..checked((int)U32(table,4))];
                int groups=checked((int)U32(table,12));
                if (groups>(table.Length-16)/12) throw new InvalidDataException("Truncated TrueType character map.");
                var mapped=new int[codes.Length];
                for (int j=0;j<codes.Length;j++)
                {
                    if (codes[j]<=0) continue;
                    uint code=(uint)codes[j];
                    int lo=0,hi=groups-1;
                    while (lo<=hi)
                    {
                        int mid=lo+(hi-lo)/2,off=16+12*mid;
                        uint start=U32(table,off),end=U32(table,off+4);
                        if (code<start) hi=mid-1;
                        else if (code>end) lo=mid+1;
                        else
                        {
                            mapped[j]=checked((ushort)(U32(table,off+8)+(format==12?code-start:0)));
                            break;
                        }
                    }
                }
                return mapped;
            }
            if (pass==0) continue;
            if (format is 0 or 6 or 10)
            {
                table=table[..(format==10?checked((int)U32(table,4)):U16(table,2))];
                int first=format==0?0:format==6?U16(table,6):checked((int)U32(table,12));
                int count=format==0?256:format==6?U16(table,8):checked((int)U32(table,16));
                var mapped=new int[codes.Length];
                for (int j=0;j<mapped.Length;j++)
                {
                    int n=codes[j]-first;
                    if (codes[j]>0 && (uint)n<count) mapped[j]=format==0?table[6+n]:U16(table,(format==6?10:20)+2*n);
                }
                return mapped;
            }
            if (format != 4) continue;
            return MapFormatFour(table, codes);
        }
        Span<ushort> macGlyphs = stackalloc ushort[256];
        macGlyphs.Clear();
        if (ReadMacRoman(macGlyphs))
        {
            var result = new int[codes.Length];
            var macCodes = PdfFontEncoding.MacRoman;
            for (int i = 0; i < codes.Length; i++)
            {
                int index = codes[i] == 0 ? -1 : macCodes.IndexOf(codes[i]);
                if (index >= 0) result[i] = macGlyphs[index];
            }
            return result;
        }
        throw new NotSupportedException("Unsupported Unicode TrueType character map.");
    }

    private static int[] MapFormatFour(ReadOnlySpan<byte> table, int[] codes)
    {
        table = table[..U16(table, 2)];
        int segments = U16(table, 6) / 2;
        var result = new int[codes.Length];
        for (int j = 0; j < codes.Length; j++)
        {
            int code = codes[j];
            if (code == 0) continue;
            for (int k = 0; k < segments; k++)
            {
                if (code > U16(table, 14 + k * 2)) continue;
                int start = U16(table, 16 + 2 * segments + k * 2);
                if (code < start) break;
                int delta = I16(table, 16 + 4 * segments + k * 2);
                int posRange = 16 + 6 * segments + k * 2, range = U16(table, posRange);
                int glyph = range == 0 ? code : U16(table, posRange + range + (code - start) * 2);
                result[j] = glyph == 0 ? 0 : (glyph + delta) & 65535;
                break;
            }
        }
        return result;
    }

    private int Offset(int glyph) => I16(Table("head"), 50) switch
    {
        0 => U16(Table("loca"), glyph * 2) * 2,
        1 => checked((int)U32(Table("loca"), glyph * 4)),
        _ => throw new InvalidDataException("Invalid TrueType loca format.")
    };

    internal int GlyphForByte(byte code) => _glyphs[code];

    internal void Draw(int glyph, Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2> quadratic)
    {
        if (glyph == -1) return;
        int components = 256;
        DrawOutline(glyph, Matrix3x2.Identity, 0, ref components, move, line, quadratic);
    }

    private void DrawOutline(int glyph, Matrix3x2 transform, int depth, ref int components, Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2> quadratic, List<Vector2>? attachmentPoints=null, bool measure=false)
    {
        if (depth > 16 || --components < 0) throw new InvalidDataException("Composite glyph nesting limit exceeded.");
        int start = Offset(glyph), end = Offset(glyph + 1);
        if (start == end) return;
        var data = Table("glyf").Slice(start, end - start);
        int contours = I16(data, 0);
        if (contours < 0)
        {
            int position = 10, componentFlags;
            if (attachmentPoints==null)
            {
                // Allocate a point list only if a component uses point attachment.
                for (int cursor=10;;)
                {
                    int component=U16(data,cursor);
                    if ((component&2)==0) {attachmentPoints=[];break;}
                    if ((component&32)==0) break;
                    cursor+=4+((component&1)!=0?4:2)+((component&8)!=0?2:(component&64)!=0?4:(component&128)!=0?8:0);
                }
            }
            int firstPoint=attachmentPoints?.Count??0;
            do
            {
                componentFlags = U16(data, position);
                int child = U16(data, position + 2);
                position += 4;
                bool offset=(componentFlags & 2)!=0;
                int x, y;
                if ((componentFlags & 1) != 0)
                {
                    x = offset?I16(data,position):U16(data,position); y = offset?I16(data,position+2):U16(data,position+2); position += 4;
                }
                else { x=offset?(sbyte)data[position]:data[position]; y=offset?(sbyte)data[position+1]:data[position+1]; position+=2; }
                var matrix = Matrix3x2.Identity;
                if ((componentFlags & 8) != 0)
                {
                    matrix.M11 = matrix.M22 = I16(data, position) / 16384f;
                    position += 2;
                }
                else if ((componentFlags & 64) != 0)
                {
                    matrix.M11 = I16(data, position) / 16384f;
                    matrix.M22 = I16(data, position + 2) / 16384f;
                    position += 4;
                }
                else if ((componentFlags & 128) != 0)
                {
                    matrix.M11 = I16(data, position) / 16384f;
                    matrix.M12 = I16(data, position + 2) / 16384f;
                    matrix.M21 = I16(data, position + 4) / 16384f;
                    matrix.M22 = I16(data, position + 6) / 16384f;
                    position += 8;
                }
                if (offset) matrix.Translation = (componentFlags & 2048) != 0 ? Vector2.TransformNormal(new(x, y), matrix) : new(x, y);
                matrix *= transform;
                if (!offset)
                {
                    var anchors=new List<Vector2>();
                    DrawOutline(child,matrix,depth+1,ref components,move,line,quadratic,anchors,true);
                    if (firstPoint+x>=attachmentPoints!.Count || y>=anchors.Count)
                        throw new InvalidDataException("Invalid composite glyph attachment point.");
                    matrix.Translation+=attachmentPoints[firstPoint+x]-anchors[y];
                }
                DrawOutline(child,matrix,depth+1,ref components,move,line,quadratic,attachmentPoints,measure);
            } while ((componentFlags & 32) != 0);
            return;
        }
        if (contours == 0) return;
        int points = U16(data, 10 + 2 * (contours - 1)) + 1;
        int pos = 10 + 2 * contours;
        pos += 2 + U16(data, pos);
        Span<byte> flags = points <= 96 ? stackalloc byte[points] : new byte[points];
        for (int i = 0; i < points;)
        {
            byte flag = data[pos++];
            int repeat = (flag & 8) == 0 ? 1 : 1 + data[pos++];
            flags.Slice(i, repeat).Fill(flag);
            i += repeat;
        }
        Span<Vector2> coords = points <= 96 ? stackalloc Vector2[points] : new Vector2[points];
        for (int axis = 0; axis < 2; axis++)
        {
            int coordinate = 0, small = 2 << axis, same = 16 << axis;
            for (int i = 0; i < points; i++)
            {
                if ((flags[i] & small) != 0)
                    coordinate += (flags[i] & same) != 0 ? data[pos++] : -data[pos++];
                else if ((flags[i] & same) == 0) { coordinate += I16(data, pos); pos += 2; }
                if (axis == 0) coords[i].X = coordinate; else coords[i].Y = coordinate;
            }
        }
        for (int i = 0; i < points; i++) coords[i] = Vector2.Transform(coords[i], transform);
        if (attachmentPoints!=null)
        {
            if (attachmentPoints.Count+points>65536) throw new InvalidDataException("Composite glyph point limit exceeded.");
            foreach (var point in coords) attachmentPoints.Add(point);
        }
        if (measure) return;
        int first = 0;
        for (int c = 0; c < contours; c++)
        {
            int last = U16(data, 10 + 2 * c);
            if (last < first) throw new InvalidDataException("Invalid glyph contour.");
            Vector2 origin = (flags[first] & 1) != 0 ? coords[first] :
                (flags[last] & 1) != 0 ? coords[last] : (coords[first] + coords[last]) / 2;
            move(origin);
            Vector2? control = null;
            for (int i = first; i <= last; i++)
            {
                var p = coords[i];
                if ((flags[i] & 1) != 0)
                {
                    if (control.HasValue) quadratic(control.Value, p); else line(p);
                    control = null;
                }
                else
                {
                    if (control.HasValue) quadratic(control.Value, (control.Value + p) / 2);
                    control = p;
                }
            }
            if (control.HasValue) quadratic(control.Value, origin);
            first = last + 1;
        }
    }
}
