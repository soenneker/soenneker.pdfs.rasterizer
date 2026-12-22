using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class CffFont
{
    private static readonly string[] StandardNames = ReadNames();
    private readonly ReadOnlyMemory<byte>[] _glyphs, _global, _local = [];
    private readonly Dictionary<int, int> _cids = [];
    private readonly ReadOnlyMemory<byte>[][] _subroutines = [];
    private readonly byte[] _selection = [];
    internal bool IsCid { get; }
    internal int Glyph(int cid) => _cids.GetValueOrDefault(cid);
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    internal int[] Encoding { get; } = new int[256];
    private readonly Matrix3x2 _matrix;
    private readonly Matrix3x2[] _fontMatrices = [];

    private static Matrix3x2 FontMatrix(double[] values)
    {
        if (values.Length != 6) throw new InvalidDataException("Invalid CFF font matrix.");
        return new((float)values[0], (float)values[1], (float)values[2], (float)values[3], (float)values[4], (float)values[5]);
    }
    private readonly PdfParseBudget _budget;

    private static string[] ReadNames()
    {
        using var reader = new StreamReader(typeof(CffFont).Assembly.GetManifestResourceStream("CffStrings.txt")!);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    internal CffFont(byte[] bytes, PdfParseBudget budget)
    {
        _budget = budget;
        ReadOnlyMemory<byte> data = bytes;
        if (bytes.AsSpan().StartsWith("OTTO"u8))
        {
            int n = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
            int p = 12;
            for (int i = 0; i < n; i++, p += 16)
            {
                if (!bytes.AsSpan(p, 4).SequenceEqual("CFF "u8)) continue;
                data = bytes.AsMemory(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p + 8)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(p + 12)));
                break;
            }
        }
        if (data.Span[0] != 1) throw new NotSupportedException("Expected a CFF1 font.");
        int pos = data.Span[2];
        _ = Index(data, ref pos);
        var tops = Index(data, ref pos);
        if (tops.Length != 1) throw new NotSupportedException("Expected a single CFF font.");
        var dict = Dictionary(tops[0].Span);
        IsCid = dict.ContainsKey(1230);
        var topMatrix = dict.GetValueOrDefault(1207);
        _matrix = topMatrix == null ? Matrix3x2.Identity : FontMatrix(topMatrix) * Matrix3x2.CreateScale(1000);
        var strings = Index(data, ref pos);
        _global = Index(data, ref pos);
        pos = checked((int)Operand(dict[17]));
        _glyphs = Index(data, ref pos);
        if (_glyphs.Length == 0) throw new InvalidDataException("Missing CFF glyphs.");
        ReadOnlyMemory<byte>[] Local(Dictionary<int, double[]> settings)
        {
            if (!settings.TryGetValue(18, out var priv)) return [];
            int start = checked((int)priv[1]);
            var local = Dictionary(data.Span.Slice(start, checked((int)priv[0])));
            if (!local.TryGetValue(19, out var subrs)) return [];
            int position = checked(start + (int)Operand(subrs));
            return Index(data, ref position);
        }
        if (IsCid)
        {
            pos = checked((int)Operand(dict[1236]));
            var fds = Index(data, ref pos);
            if (fds.Length is 0 or > 256) throw new InvalidDataException("Invalid CID font dictionary count.");
            _subroutines = new ReadOnlyMemory<byte>[fds.Length][];
            _fontMatrices = new Matrix3x2[fds.Length];
            for (int i = 0; i < fds.Length; i++)
            {
                var fd = Dictionary(fds[i].Span);
                _fontMatrices[i] = fd.TryGetValue(1207, out var localMatrix)
                    ? FontMatrix(localMatrix) * (topMatrix == null ? Matrix3x2.CreateScale(1000) : _matrix)
                    : _matrix;
                _subroutines[i] = Local(fd);
            }
            pos = checked((int)Operand(dict[1237]));
            _selection = new byte[_glyphs.Length];
            switch (data.Span[pos++])
            {
                case 0: data.Span.Slice(pos, _glyphs.Length).CopyTo(_selection); break;
                case 3:
                    int runs = U16(data, ref pos), first = U16(data, ref pos);
                    if (first != 0) throw new InvalidDataException("Invalid CFF FDSelect origin.");
                    for (int i = 0; i < runs; i++)
                    {
                        byte fd = data.Span[pos++];
                        int end = U16(data, ref pos);
                        if (end <= first) throw new InvalidDataException("Invalid CFF FDSelect range.");
                        _selection.AsSpan(first, end - first).Fill(fd);
                        first = end;
                    }
                    if (first != _glyphs.Length) throw new InvalidDataException("Incomplete CFF FDSelect.");
                    break;
                default: throw new InvalidDataException("Invalid CFF FDSelect format.");
            }
            foreach (byte fd in _selection) if (fd >= fds.Length) throw new InvalidDataException("Missing CID font dictionary.");
        }
        else _local = Local(dict);
        string Name(int sid)
        {
            if (sid < StandardNames.Length) return StandardNames[sid];
            var text = strings[sid - StandardNames.Length];
            if (text.Length > 127) throw new InvalidDataException("Oversized CFF glyph name.");
            return System.Text.Encoding.ASCII.GetString(text.Span);
        }
        _ids[".notdef"] = 0;
        pos = checked((int)(dict.GetValueOrDefault(15)?[0] ?? 0));
        int charset = pos;
        ReadOnlySpan<ushort> expert = charset == 1 ? CffExpert.FullCharset : CffExpert.SubsetCharset;
        if (charset < 3 && (IsCid || _glyphs.Length > (charset == 0 ? 229 : expert.Length)))
            throw new InvalidDataException("Invalid predefined CFF charset.");
        int format = charset < 3 ? -1 : data.Span[pos++];
        for (int g = 1; g < _glyphs.Length;)
        {
            budget.Value();
            int sid = format >= 0 ? U16(data, ref pos) : charset == 0 ? g : expert[g];
            int count = format switch { -1 or 0 => 1, 1 => 1 + data.Span[pos++], 2 => 1 + U16(data, ref pos), _ => throw new InvalidDataException("Invalid CFF charset.") };
            if (count > _glyphs.Length - g) throw new InvalidDataException("Invalid CFF charset range.");
            for (int j = 0; j < count; j++)
            {
                if (IsCid) _cids.Add(sid + j, g++);
                else _ids.Add(Name(sid + j), g++);
            }
        }
        if (IsCid) return;
        pos = checked((int)(dict.GetValueOrDefault(16)?[0] ?? 0));
        if (pos == 0) { Array.Copy(MapNames(PdfFontEncoding.StandardGlyphNames), Encoding, 256); return; }
        if (pos == 1)
        {
            for (int code = 0; code < Encoding.Length; code++)
                Encoding[code] = Glyph(StandardNames[CffExpert.Encoding[code]]);
            return;
        }
        int kind = data.Span[pos++], records = data.Span[pos++], glyph = 1;
        for (int i = 0; i < records; i++)
        {
            int first = data.Span[pos++];
            int count = (kind & 127) switch { 0 => 1, 1 => 1 + data.Span[pos++], _ => throw new InvalidDataException("Invalid CFF encoding.") };
            for (int j = 0; j < count; j++) { if (glyph >= _glyphs.Length) throw new InvalidDataException("CFF encoding exceeds charset."); Encoding[first + j] = glyph++; }
        }
        if ((kind & 128) != 0)
        {
            int count = data.Span[pos++];
            for (int j = 0; j < count; j++) { int code = data.Span[pos++]; Encoding[code] = _ids[Name(U16(data, ref pos))]; }
        }
    }

    internal int[] MapNames(string[] names) => names.Select(n => _ids.GetValueOrDefault(n)).ToArray();
    internal int Glyph(string name) => _ids.GetValueOrDefault(name);
    internal void Draw(int glyph, Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2, Vector2> curve)
    {
        Matrix3x2 matrix = IsCid ? _fontMatrices[_selection[glyph]] : _matrix;
        DrawGlyph(glyph, matrix, false);

        void DrawGlyph(int index, Matrix3x2 transform, bool component)
        {
            var interpreter = new Type2Glyph(_global, IsCid ? _subroutines[_selection[index]] : _local, _budget,
                p => move(Vector2.Transform(p, transform)), p => line(Vector2.Transform(p, transform)),
                (a, b, c) => curve(Vector2.Transform(a, transform), Vector2.Transform(b, transform), Vector2.Transform(c, transform)));
            interpreter.Draw(_glyphs[index]);
            if (interpreter.Composite is not { } parts) return;
            if (component || IsCid) throw new InvalidDataException("Invalid composite CFF glyph.");
            int Resolve(int code)
            {
                var name = PdfFontEncoding.StandardGlyphNames[code];
                if (name == ".notdef" || !_ids.TryGetValue(name, out int id))
                    throw new InvalidDataException("Missing composite CFF component.");
                return id;
            }
            DrawGlyph(Resolve(parts.Base), transform, true);
            DrawGlyph(Resolve(parts.Accent), Matrix3x2.CreateTranslation(parts.Offset) * transform, true);
        }
    }

    private static double Operand(double[] values) => values.Length == 1 ? values[0] : throw new InvalidDataException("Invalid CFF DICT operand count.");

    private static int U16(ReadOnlyMemory<byte> data, ref int pos)
    {
        int result = BinaryPrimitives.ReadUInt16BigEndian(data.Span[pos..]); pos += 2; return result;
    }

    private static ReadOnlyMemory<byte>[] Index(ReadOnlyMemory<byte> data, ref int pos)
    {
        int count = U16(data, ref pos);
        if (count == 0) return [];
        int size = data.Span[pos++];
        if (size is < 1 or > 4) throw new InvalidDataException("Invalid CFF offset size.");
        int start = checked(pos + size * (count + 1)), previous = 1;
        var result = new ReadOnlyMemory<byte>[count];
        for (int i = 0; i <= count; i++)
        {
            int offset = 0;
            for (int j = 0; j < size; j++) offset = checked(offset * 256 + data.Span[pos++]);
            if (offset < previous || i == 0 && offset != 1) throw new InvalidDataException("Invalid CFF index.");
            if (i > 0) result[i - 1] = data.Slice(checked(start + previous - 1), offset - previous);
            previous = offset;
        }
        pos = checked(start + previous - 1);
        return result;
    }

    private static double ReadReal(ReadOnlySpan<byte> data, ref int index)
    {
        // Each byte can expand to two E- sequences before the length check.
        Span<char> text = stackalloc char[64 + 4];
        int length = 0;
        while (true)
        {
            int pair = data[index++];
            for (int shift = 4; shift >= 0; shift -= 4)
            {
                int digit = (pair >> shift) & 15;
                if (digit == 15)
                    break;
                if (digit == 13)
                    throw new InvalidDataException("Invalid CFF real.");

                text[length++] = digit switch { 10 => '.', 11 or 12 => 'E', 14 => '-', _ => (char)('0' + digit) };
                if (digit == 12)
                    text[length++] = '-';
            }

            if (length > 64)
                throw new InvalidDataException("Oversized CFF real.");
            if ((pair >> 4) == 15 || (pair & 15) == 15)
                return double.Parse(text[..length], CultureInfo.InvariantCulture);
        }
    }

    private static Dictionary<int, double[]> Dictionary(ReadOnlySpan<byte> data)
    {
        var values = new List<double>();
        var dict = new Dictionary<int, double[]>();
        for (int i = 0; i < data.Length;)
        {
            int op = data[i++];
            if (op <= 21)
            {
                if (op == 12) op = 1200 + data[i++];
                dict.Add(op, values.ToArray()); values.Clear(); continue;
            }
            if (values.Count >= 48) throw new InvalidDataException("CFF DICT stack overflow.");
            if (op == 30)
            {
                values.Add(ReadReal(data, ref i));
            }
            else if (op == 29) { values.Add(BinaryPrimitives.ReadInt32BigEndian(data[i..])); i += 4; }
            else values.Add(Number(op, data, ref i));
        }
        return dict;
    }

    internal static float Number(int op, ReadOnlySpan<byte> data, ref int pos)
    {
        if (op == 28) { int v = BinaryPrimitives.ReadInt16BigEndian(data[pos..]); pos += 2; return v; }
        if (op == 255) { int v = BinaryPrimitives.ReadInt32BigEndian(data[pos..]); pos += 4; return v / 65536f; }
        return op switch
        {
            >= 32 and <= 246 => op - 139,
            >= 247 and <= 250 => (op - 247) * 256 + data[pos++] + 108,
            >= 251 and <= 254 => -(op - 251) * 256 - data[pos++] - 108,
            _ => throw new InvalidDataException("Invalid CFF number.")
        };
    }
}
