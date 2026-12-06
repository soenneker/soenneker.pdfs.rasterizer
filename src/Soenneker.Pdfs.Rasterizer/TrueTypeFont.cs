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
        if (UnitsPerEm == 0) throw new InvalidDataException("Invalid font units.");
        if (!byteMap) return;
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
                    for (int code = 0; code < 256; code++) _glyphs[code] = mapping[6 + code];
                    return;
                case 6:
                    int first = U16(mapping, 6), entries = U16(mapping, 8);
                    for (int j = 0; j < entries && first + j < 256; j++)
                        _glyphs[first + j] = (ushort)U16(mapping, 10 + 2 * j);
                    return;
            }
        }
        throw new NotSupportedException("Unsupported embedded TrueType character map.");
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

    internal int[] MapUnicode(int[] codes)
    {
        var cmap = Table("cmap");
        for (int i = 0; i < U16(cmap, 2); i++)
        {
            int pos = 4 + i * 8, platform = U16(cmap, pos), encoding = U16(cmap, pos + 2);
            if (platform != 0 && !(platform == 3 && encoding is 1 or 10)) continue;
            var table = cmap[checked((int)U32(cmap, pos + 4))..];
            if (U16(table, 0) != 4) continue;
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
        throw new NotSupportedException("Expected a Unicode format 4 font character map.");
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
        int components = 256;
        DrawOutline(glyph, Matrix3x2.Identity, 0, ref components, move, line, quadratic);
    }

    private void DrawOutline(int glyph, Matrix3x2 transform, int depth, ref int components, Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2> quadratic)
    {
        if (depth > 16 || --components < 0) throw new InvalidDataException("Composite glyph nesting limit exceeded.");
        int start = Offset(glyph), end = Offset(glyph + 1);
        if (start == end) return;
        var data = Table("glyf").Slice(start, end - start);
        int contours = I16(data, 0);
        if (contours < 0)
        {
            int position = 10, componentFlags;
            do
            {
                componentFlags = U16(data, position);
                int child = U16(data, position + 2);
                position += 4;
                if ((componentFlags & 2) == 0) throw new NotSupportedException("Point-matched composite glyphs are unsupported.");
                int x, y;
                if ((componentFlags & 1) != 0)
                {
                    x = I16(data, position); y = I16(data, position + 2); position += 4;
                }
                else { x = (sbyte)data[position++]; y = (sbyte)data[position++]; }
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
                matrix.Translation = (componentFlags & 2048) != 0 ? Vector2.TransformNormal(new(x, y), matrix) : new(x, y);
                DrawOutline(child, matrix * transform, depth + 1, ref components, move, line, quadratic);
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
