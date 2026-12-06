using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

// Read font data declarations without executing the surrounding PostScript program.
internal sealed class Type1Font
{
    private readonly Dictionary<string, int> _names = new(StringComparer.Ordinal);
    private readonly List<ReadOnlyMemory<byte>> _glyphs = [default];
    private readonly Dictionary<int, ReadOnlyMemory<byte>> _subrs = [];
    private readonly PdfParseBudget _budget;
    private readonly Dictionary<int,ReadOnlyMemory<byte>> _procedures=[];
    private readonly Dictionary<int,PdfCalculator> _compiled=[];

    private PdfCalculator Procedure(int index)
    {
        if (_compiled.TryGetValue(index,out var program)) return program;
        if (!_procedures.TryGetValue(index,out var source)) throw new NotSupportedException("Unsupported Type 1 OtherSubr.");
        program=new PdfCalculator(source.ToArray(),_budget);
        _compiled.Add(index,program);
        return program;
    }
    private Matrix3x2 _matrix = Matrix3x2.Identity;
    internal bool Stroked { get; }
    internal float StrokeWidth { get; }
    internal Matrix3x2 FontMatrix => _matrix;
    internal int[] Encoding { get; }
    internal int Glyph(string name) => _names.GetValueOrDefault(name);

    internal Type1Font(byte[] font, int clearLength, int encryptedLength, PdfParseBudget budget)
    {
        if (clearLength < 0 || encryptedLength < 0 || (long)clearLength + encryptedLength > font.Length)
            throw new InvalidDataException("Invalid Type 1 font segments.");
        _budget = budget;
        var names = new string[256];
        Array.Fill(names, ".notdef");
        var header = new PdfReader(font, budget, end: clearLength);
        string prev = "", earlier = "";
        bool encoding = false;
        for (string token = header.Token(); token != ""; token = header.Token())
        {
            budget.Value();
            if (token == "(") { header.ReadString(token); continue; }
            if (token == "/FontMatrix")
            {
                string open = header.Token();
                if (open is not ("[" or "{")) throw new InvalidDataException("Invalid Type 1 FontMatrix.");
                var m = new float[6];
                for (int i = 0; i < 6; i++) m[i] = PdfDocument.ParseNumber(header.Token()) * 1000;
                header.Expect(open == "[" ? "]" : "}");
                _matrix = new(m[0],m[1],m[2],m[3],m[4],m[5]);
            }
            else if (token == "/PaintType") Stroked = header.Token() switch
            {
                "0" => false, "2" => true, _ => throw new InvalidDataException("Invalid Type 1 paint type.")
            };
            else if (token == "/StrokeWidth")
            {
                StrokeWidth=PdfDocument.ParseNumber(header.Token());
                if (StrokeWidth<0) throw new InvalidDataException("Negative Type 1 stroke width.");
            }
            else if (token == "/Encoding") encoding = true;
            else if (encoding && token == "StandardEncoding") Array.Copy(PdfFontEncoding.StandardGlyphNames, names, 256);
            else if (encoding && token == "put" && prev.StartsWith('/') && int.TryParse(earlier, out int code) && (uint)code < 256)
                names[code] = prev[1..];
            else if (encoding && token == "def") encoding = false;
            earlier = prev; prev = token;
        }
        var encrypted = font.AsSpan(clearLength, encryptedLength);
        bool hex = encrypted.Length >= 4;
        for (int i = 0; hex && i < 4; i++) hex = Uri.IsHexDigit((char)encrypted[i]);
        if (hex)
        {
            byte[] binary = new byte[encrypted.Length / 2];
            int high = -1, length = 0;
            foreach (byte b in encrypted)
            {
                if (b is 9 or 10 or 13 or 32) continue;
                int value = Uri.FromHex((char)b);
                if (high < 0) high = value;
                else { binary[length++] = (byte)(high * 16 + value); high = -1; }
            }
            if (high >= 0) throw new InvalidDataException("Truncated Type 1 eexec data.");
            encrypted = binary.AsSpan(0, length);
        }
        if (encrypted.Length < 4) throw new InvalidDataException("Missing Type 1 private dictionary.");
        Decrypt(encrypted, 55665, budget);
        byte[] privateData = encrypted[4..].ToArray();
        var reader = new PdfReader(privateData, budget);
        bool chars = false;
        int lenIV = 4;
        earlier = prev = "";
        for (string token = reader.Token(); token != ""; token = reader.Token())
        {
            budget.Value();
            if (prev=="/OtherSubrs" && token=="[")
            {
                int index=0;
                for (string item=reader.Token();item!="]";item=reader.Token())
                {
                    budget.Value();
                    if (item is "bind" or "executeonly" or "readonly" or "noaccess") continue;
                    if (item=="null") {index++;continue;}
                    // Dynamically constructed arrays may also contain executable
                    // setup code. Defer unsupported entries until a glyph calls them.
                    if (item!="{") break;
                    if (index>=256) throw new InvalidDataException("Excessive Type 1 procedure count.");
                    int start=reader.Position-1,depth=1;
                    while (depth!=0)
                    {
                        var part=reader.Token();
                        budget.Value();
                        if (part=="(") reader.ReadString(part);
                        if (part=="{") depth++;
                        if (part=="}") depth--;
                        if (part.Length==0 || depth>64 || reader.Position-start>65536)
                            throw new InvalidDataException("Excessive Type 1 procedure.");
                    }
                    if (index>=4) _procedures[index]=privateData.AsMemory(start,reader.Position-start);
                    index++;
                }
            }
            else if (token == "/lenIV")
            {
                lenIV = int.Parse(reader.Token(), CultureInfo.InvariantCulture);
                if (lenIV is < -1 or > 255) throw new InvalidDataException("Invalid Type 1 lenIV.");
            }
            else if (token == "/CharStrings") chars = true;
            else if (token == "(") reader.ReadString(token);
            else if (token == "closefile") break;
            else if (token is "RD" or "-|" && int.TryParse(prev, NumberStyles.None, CultureInfo.InvariantCulture, out int length))
            {
                var body = reader.Type1Binary(length);
                if (lenIV >= 0)
                {
                    if (length < lenIV) throw new InvalidDataException("Truncated Type 1 charstring.");
                    Decrypt(body.Span, 4330, budget);
                    body = body[lenIV..];
                }
                if (chars)
                {
                    if (!earlier.StartsWith('/') || _glyphs.Count >= 65536) throw new InvalidDataException("Invalid Type 1 glyph dictionary.");
                    if (earlier == "/.notdef") _glyphs[0] = body;
                    else { _names.Add(earlier[1..], _glyphs.Count); _glyphs.Add(body); }
                }
                else if (int.TryParse(earlier, out int subr) && (uint)subr < 65536) _subrs.Add(subr, body);
                else throw new InvalidDataException("Invalid Type 1 subroutine index.");
            }
            earlier = prev; prev = token;
        }
        if (!chars || _glyphs[0].IsEmpty) throw new InvalidDataException("Missing Type 1 glyph dictionary.");
        Encoding = Array.ConvertAll(names, Glyph);
    }

    private static void Decrypt(Span<byte> data, ushort key, PdfParseBudget budget)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 4095) == 0) budget.Scan(Math.Min(4096, data.Length-i));
            byte cipher = data[i];
            data[i] = (byte)(cipher ^ (key >> 8));
            key = unchecked((ushort)((cipher + key) * 52845 + 22719));
        }
    }

    internal void Draw(int glyph, Action<Vector2> move, Action<Vector2> line, Action<Vector2,Vector2,Vector2> curve)
    {
        Paint(glyph, Vector2.Zero, 0);
        void Paint(int id, Vector2 offset, int depth)
        {
            if (depth > 2) throw new InvalidDataException("Excessive Type 1 glyph composition.");
            Vector2 Map(Vector2 p) => Vector2.Transform(p + offset, _matrix);
            var interpreter = new Type1Glyph(_budget, _subrs, Procedure, Stroked, p => move(Map(p)), p => line(Map(p)),
                (a,b,c) => curve(Map(a),Map(b),Map(c)), (code, delta) =>
                {
                    if ((uint)code >= 256 || !_names.TryGetValue(PdfFontEncoding.StandardGlyphNames[code], out int child))
                        throw new InvalidDataException("Missing Type 1 composite glyph component.");
                    Paint(child, offset + delta, depth + 1);
                });
            interpreter.Draw(_glyphs[id]);
        }
    }
}
