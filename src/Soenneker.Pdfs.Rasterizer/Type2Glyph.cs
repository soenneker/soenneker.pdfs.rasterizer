using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Type2Glyph(ReadOnlyMemory<byte>[] global, ReadOnlyMemory<byte>[] local, PdfParseBudget budget,
    Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2, Vector2> curve)
{
    private readonly List<float> _args = [];
    internal (Vector2 Offset, int Base, int Accent)? Composite { get; private set; }
    private int _stems;
    private float[]? _storage;
    private uint _random = 1;

    private float Pop()
    {
        if (_args.Count == 0) throw new InvalidDataException("CFF operand stack underflow.");
        float value = _args[^1];
        _args.RemoveAt(_args.Count - 1);
        return value;
    }

    private void Push(float value)
    {
        if (!float.IsFinite(value) || _args.Count == 48) throw new InvalidDataException("Invalid CFF operand.");
        _args.Add(value);
    }

    private int PopInteger()
    {
        float value = Pop();
        if (value != MathF.Truncate(value)) throw new InvalidDataException("Expected integer CFF operand.");
        return checked((int)value);
    }

    private void StackOperator(int op)
    {
        switch (op)
        {
            case 1203: case 1204: case 1210: case 1211: case 1212: case 1215: case 1224:
                float b = Pop(), a = Pop();
                Push(op switch
                {
                    1203 => a != 0 && b != 0 ? 1 : 0, 1204 => a != 0 || b != 0 ? 1 : 0,
                    1210 => a + b, 1211 => a - b, 1212 => a / b, 1215 => a == b ? 1 : 0, _ => a * b
                });
                break;
            case 1205: Push(Pop() == 0 ? 1 : 0); break;
            case 1209: Push(Math.Abs(Pop())); break;
            case 1214: Push(-Pop()); break;
            case 1218: Pop(); break;
            case 1220: case 1221:
                int slot = PopInteger();
                if ((uint)slot >= 32) throw new InvalidDataException("Invalid CFF transient array index.");
                _storage ??= new float[32];
                if (op == 1220) _storage[slot] = Pop();
                else Push(_storage[slot]);
                break;
            case 1222:
                float v2 = Pop(), v1 = Pop(), s2 = Pop(), s1 = Pop();
                Push(v1 <= v2 ? s1 : s2);
                break;
            case 1223:
                _random = unchecked(_random * 1664525 + 1013904223);
                Push(((_random >> 8) + 1) / 16777216f);
                break;
            case 1226: Push(MathF.Sqrt(Pop())); break;
            case 1227: Push(_args[^1]); break;
            case 1228:
                (_args[^1], _args[^2]) = (_args[^2], _args[^1]);
                break;
            case 1229:
                int index = Math.Max(0, PopInteger());
                if (index >= _args.Count) throw new InvalidDataException("Invalid CFF stack index.");
                Push(_args[_args.Count - index - 1]);
                break;
            case 1230:
                int shift = PopInteger(), count = PopInteger();
                if (count < 0 || count > _args.Count) throw new InvalidDataException("Invalid CFF stack roll.");
                if (count < 2) break;
                shift = ((shift % count) + count) % count;
                int start = _args.Count - count;
                _args.Reverse(start, count);
                _args.Reverse(start, shift);
                _args.Reverse(start + shift, count - shift);
                break;
            default: throw new NotSupportedException($"Unsupported CFF Type 2 operator {op}.");
        }
    }
    private bool _widthSeen, _open;
    private Vector2 _point, _start;

    private void Close() { if (_open && _point != _start) line(_start); _open = false; }
    private void Move(float x, float y) { Close(); _point += new Vector2(x, y); _start = _point; _open = true; move(_point); }
    private void Line(float x, float y) { if (!_open) throw new InvalidDataException("Missing CFF move."); _point += new Vector2(x, y); line(_point); }
    private void Curve(float x1, float y1, float x2, float y2, float x3, float y3)
    {
        if (!_open) throw new InvalidDataException("Missing CFF move.");
        var a = _point + new Vector2(x1, y1); var b = a + new Vector2(x2, y2); _point = b + new Vector2(x3, y3); curve(a, b, _point);
    }
    internal void Draw(ReadOnlyMemory<byte> program) { if (!Execute(program, 0)) throw new InvalidDataException("Missing CFF endchar."); }
    private void Width(bool extra) { if (!_widthSeen && extra) _args.RemoveAt(0); _widthSeen = true; }
    private void Count(int expected) { if (_args.Count != expected) throw new InvalidDataException("Invalid CFF operand count."); }

    private bool Execute(ReadOnlyMemory<byte> program, int depth)
    {
        if (depth > 10) throw new InvalidDataException("CFF subroutine depth exceeded.");
        var bytes = program.Span; var a = _args;
        for (int pos = 0; pos < bytes.Length;)
        {
            budget.Value();
            int op = bytes[pos++];
            if (op == 28 || op >= 32)
            {
                if (a.Count >= 48) throw new InvalidDataException("CFF operand stack overflow.");
                a.Add(CffFont.Number(op, bytes, ref pos)); continue;
            }
            if (op == 12) op = 1200 + bytes[pos++];
            int n = a.Count, i = 0;
            switch (op)
            {
                case 1:
                case 3:
                case 18:
                case 23:
                case 19:
                case 20:
                    Width((n & 1) != 0);
                    if ((a.Count & 1) != 0 || (_stems += a.Count / 2) > 96) throw new InvalidDataException("Invalid CFF stem hints.");
                    if (op is 19 or 20) pos += (_stems + 7) / 8;
                    if (pos > bytes.Length) throw new InvalidDataException("Truncated CFF hint mask.");
                    break;
                case 4:
                case 21:
                case 22:
                    int operands = op == 21 ? 2 : 1;
                    Width(n > operands); Count(operands);
                    Move(op == 4 ? 0 : a[0], op == 4 ? a[0] : op == 21 ? a[1] : 0);
                    break;
                case 5: while (i < n) { Line(a[i], a[i + 1]); i += 2; } break;
                case 6:
                case 7:
                    bool horizontal = op == 6;
                    foreach (float delta in a) { Line(horizontal ? delta : 0, horizontal ? 0 : delta); horizontal = !horizontal; }
                    break;
                case 8:
                case 24:
                    while (i < n - (op == 24 ? 2 : 0)) { Curve(a[i], a[i + 1], a[i + 2], a[i + 3], a[i + 4], a[i + 5]); i += 6; }
                    if (op == 24) Line(a[i], a[i + 1]);
                    break;
                case 25:
                    while (i < n - 6) { Line(a[i], a[i + 1]); i += 2; }
                    Curve(a[i], a[i + 1], a[i + 2], a[i + 3], a[i + 4], a[i + 5]); break;
                case 26:
                case 27:
                    float optional = (n & 1) != 0 ? a[i++] : 0;
                    while (i < n)
                    {
                        if (op == 26) Curve(optional, a[i], a[i + 1], a[i + 2], 0, a[i + 3]);
                        else Curve(a[i], optional, a[i + 1], a[i + 2], a[i + 3], 0);
                        optional = 0; i += 4;
                    }
                    break;
                case 30:
                case 31:
                    bool h = op == 31;
                    while (i < n)
                    {
                        bool extra = n - i == 5;
                        float last = extra ? a[i + 4] : 0;
                        if (h) Curve(a[i], 0, a[i + 1], a[i + 2], last, a[i + 3]);
                        else Curve(0, a[i], a[i + 1], a[i + 2], a[i + 3], last);
                        i += extra ? 5 : 4; h = !h;
                    }
                    break;
                case 10:
                case 29:
                    var table = op == 10 ? local : global;
                    int index = checked((int)a[^1] + (table.Length < 1240 ? 107 : table.Length < 33900 ? 1131 : 32768));
                    a.RemoveAt(n - 1);
                    if (Execute(table[index], depth + 1)) return true;
                    continue;
                case 11: if (depth == 0) throw new InvalidDataException("Unexpected CFF return."); return false;
                case 14:
                    Width(n is 1 or 5);
                    if (a.Count != 0)
                    {
                        Count(4);
                        int accent = PopInteger(), baseCode = PopInteger();
                        if ((uint)accent > 255 || (uint)baseCode > 255) throw new InvalidDataException("Invalid composite CFF character code.");
                        Composite = (new Vector2(a[0], a[1]), baseCode, accent);
                    }
                    Close(); return true;
                case 1200: break; // Obsolete dotsection hint.
                case >= 1203 and <= 1230: StackOperator(op); continue;
                case 1234:
                    Count(7); Curve(a[0], 0, a[1], a[2], a[3], 0); Curve(a[4], 0, a[5], -a[2], a[6], 0); break;
                case 1235:
                    Count(13); Curve(a[0], a[1], a[2], a[3], a[4], a[5]); Curve(a[6], a[7], a[8], a[9], a[10], a[11]); break;
                case 1236:
                    Count(9); Curve(a[0], a[1], a[2], a[3], a[4], 0); Curve(a[5], 0, a[6], a[7], a[8], -a[1] - a[3] - a[7]); break;
                case 1237:
                    Count(11);
                    float sx = a[0] + a[2] + a[4] + a[6] + a[8], sy = a[1] + a[3] + a[5] + a[7] + a[9];
                    Curve(a[0], a[1], a[2], a[3], a[4], a[5]);
                    Curve(a[6], a[7], a[8], a[9], Math.Abs(sx) > Math.Abs(sy) ? a[10] : -sx, Math.Abs(sx) > Math.Abs(sy) ? -sy : a[10]);
                    break;
                default: throw new NotSupportedException($"Unsupported CFF Type 2 operator {op}.");
            }
            a.Clear();
        }
        throw new InvalidDataException("Unterminated CFF program.");
    }
}
