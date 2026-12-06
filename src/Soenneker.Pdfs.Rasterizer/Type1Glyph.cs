using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Soenneker.Pdfs.Rasterizer;

internal sealed class Type1Glyph(PdfParseBudget budget, Dictionary<int, ReadOnlyMemory<byte>> subrs, Func<int,PdfCalculator> procedure, bool stroked,
    Action<Vector2> move, Action<Vector2> line, Action<Vector2, Vector2, Vector2> curve,
    Action<int, Vector2> component)
{
    private readonly List<float> _args = [];
    private readonly Stack<float> _results = new();
    private List<Vector2>? _flex;
    private Vector2 _point, _start, _bearing;
    private bool _open;

    private void Count(int n)
    {
        if (_args.Count != n) throw new InvalidDataException("Invalid Type 1 operand count.");
    }

    private void CallProcedure(int index,int count)
    {
        Span<CalculatorValue> stack=stackalloc CalculatorValue[100];
        int used=_results.Count;
        if (used+count>stack.Length) throw new InvalidDataException("Type 1 procedure operand limit exceeded.");
        for (int i=used-1;i>=0;i--) stack[i]=CalculatorValue.Real(_results.Pop());
        for (int i=0;i<count;i++)
        {
            float value=Pop();
            stack[used++]=value==Math.Truncate(value) && (double)value>=int.MinValue && (double)value<=int.MaxValue
                ?CalculatorValue.Integer((int)value):CalculatorValue.Real(value);
        }
        used=procedure(index).Execute(stack,used);
        for (int i=0;i<used;i++)
        {
            float value=(float)stack[i].Number;
            if (!float.IsFinite(value)) throw new InvalidDataException("Invalid Type 1 procedure result.");
            _results.Push(value);
        }
    }

    private float Pop()
    {
        float v = _args[^1];
        _args.RemoveAt(_args.Count - 1);
        return v;
    }

    private void Push(float v)
    {
        if (_args.Count >= 24 || !float.IsFinite(v)) throw new InvalidDataException("Invalid Type 1 operand stack.");
        _args.Add(v);
    }

    private void Close()
    {
        if (_open && _start != _point) line(_start);
        _open = false;
    }

    private void Move(float x, float y)
    {
        if (_flex == null && !stroked) Close();
        _point += new Vector2(x,y);
        if (_flex != null) return;
        _start = _point;
        _open = true;
        move(_point);
    }

    private void Line(float x, float y)
    {
        if (!_open) throw new InvalidDataException("Missing Type 1 moveto.");
        _point += new Vector2(x,y);
        line(_point);
    }

    private void Curve(Vector2 d1, Vector2 d2, Vector2 d3)
    {
        if (!_open) throw new InvalidDataException("Missing Type 1 moveto.");
        var a = _point + d1;
        var b = a + d2;
        _point = b + d3;
        curve(a,b,_point);
    }

    internal void Draw(ReadOnlyMemory<byte> program)
    {
        if (!Execute(program, 0)) throw new InvalidDataException("Missing Type 1 endchar.");
    }

    private bool Execute(ReadOnlyMemory<byte> program, int depth)
    {
        if (depth > 10) throw new InvalidDataException("Type 1 subroutine depth exceeded.");
        var data = program.Span;
        var a = _args;
        for (int pos = 0; pos < data.Length;)
        {
            budget.Value();
            int op = data[pos++];
            if (op >= 32)
            {
                if (op == 255) { Push(BinaryPrimitives.ReadInt32BigEndian(data[pos..])); pos += 4; }
                else Push(CffFont.Number(op, data, ref pos));
                continue;
            }
            if (op == 12) op = 1200 + data[pos++];
            switch (op)
            {
                case 1: case 3: Count(2); break;
                case 1201: case 1202: Count(6); break;
                case 1200: Count(0); break;
                case 15: // Obsolete Type 1 operator found in older embedded fonts.
                    Pop();
                    Pop();
                    continue;
                case 13: Count(2); _point = _bearing = new(a[0], 0); break;
                case 1207: Count(4); _point = _bearing = new(a[0],a[1]); break;
                case 4: Count(1); Move(0,a[0]); break;
                case 21: Count(2); Move(a[0],a[1]); break;
                case 22: Count(1); Move(a[0],0); break;
                case 5: Count(2); Line(a[0],a[1]); break;
                case 6: Count(1); Line(a[0],0); break;
                case 7: Count(1); Line(0,a[0]); break;
                case 8: Count(6); Curve(new(a[0],a[1]),new(a[2],a[3]),new(a[4],a[5])); break;
                case 30: Count(4); Curve(new(0,a[0]),new(a[1],a[2]),new(a[3],0)); break;
                case 31: Count(4); Curve(new(a[0],0),new(a[1],a[2]),new(0,a[3])); break;
                case 9: Count(0); Close(); break;
                case 10:
                    int index = checked((int)Pop());
                    if (Execute(subrs[index],depth+1)) return true;
                    continue;
                case 11:
                    if (depth == 0) throw new InvalidDataException("Unexpected Type 1 return.");
                    return false;
                case 1212:
                    float divisor = Pop();
                    Push(Pop()/divisor);
                    continue;
                case 1216:
                    int other = checked((int)Pop()), n = checked((int)Pop());
                    if (n > a.Count || n < 0) throw new InvalidDataException("Invalid Type 1 OtherSubr operands.");
                    if (other == 3 && n == 1) { _results.Clear(); _results.Push(Pop()); }
                    else if (other == 1 && n == 0 && _flex == null) _flex = [];
                    else if (other == 2 && n == 0 && _flex is { Count: < 7 }) _flex.Add(_point);
                    else if (other == 0 && n == 3 && _flex is { Count: 7 })
                    {
                        curve(_flex[1],_flex[2],_flex[3]); curve(_flex[4],_flex[5],_flex[6]);
                        _results.Clear(); _results.Push(_point.Y); _results.Push(_point.X);
                        _flex = null; a.RemoveRange(a.Count - n,n);
                    }
                    else if (other>=4) CallProcedure(other,n);
                    else throw new InvalidDataException("Invalid Type 1 OtherSubr call.");
                    continue;
                case 1217:
                    if (!_results.TryPop(out float v)) throw new InvalidDataException("Missing Type 1 OtherSubr result.");
                    Push(v); continue;
                case 1233: Count(2); _point = new(a[0],a[1]); break;
                case 1206:
                    Count(5);
                    component(checked((int)a[3]), Vector2.Zero);
                    component(checked((int)a[4]), _bearing + new Vector2(a[1]-a[0],a[2]));
                    return true;
                case 14:
                    Count(0); if (!stroked) Close(); return true;
                default: throw new NotSupportedException($"Unsupported Type 1 charstring operator {op}.");
            }
            a.Clear();
        }
        throw new InvalidDataException("Unterminated Type 1 charstring.");
    }
}
